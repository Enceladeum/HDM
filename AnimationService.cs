using System;
using System.Collections.Generic;
using System.Text;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.System.Input;
using FFXIVClientStructs.FFXIV.Client.UI;
using CSCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace HDM;

/// <summary>
/// Action-timeline triggers for a guised actor, with a hard safety rule: we
/// never leave the character in a locked mode.
///
/// The v0.1 build looped animations by entering <c>CharacterModes.AnimLock</c>
/// (Brio's poser pattern). That is the classic footgun — AnimLock blocks logout
/// and movement, and the game surfaces it as "you cannot do that while operating
/// a siege machine." If tracking was lost (e.g. a zone change cleared it) the
/// actor could never be un-locked from the UI. This rewrite removes AnimLock
/// from the normal flow entirely:
///
///  - One-shot: <c>TimelineSequencer.PlayTimeline(id)</c>. Blends once over the
///    current base; the game blends back on its own. Never touches Mode.
///  - Loop: set <c>Timeline.BaseOverride = id</c> and blend the same id for a
///    gap-free start. BaseOverride "forces base animation when the character is
///    in a Normal OR AnimLock state" (FFXIVClientStructs) — so we get the loop
///    while STAYING in Normal. The actor can still move and log out. Trade-off:
///    the override may drop if the actor starts moving; that self-healing miss
///    is vastly preferable to a locked character.
///  - Speed: a DUAL hook, Brio's proven pattern (single-hooking OverallSpeed was the v1/v2 bug —
///    Galatea Magna's idle kept bobbing because the pinned OverallSpeed never reached the running
///    slots):
///      * <c>CalculateAndApplyOverallSpeed</c> — re-writes <c>Timeline.OverallSpeed</c> AFTER
///        <c>Original()</c> and returns true, so the container-level speed (particles, and the
///        value the animator re-derives from) holds at our pinned freeze (0) / slow-mo.
///      * <c>ActionTimelineSequencer.SetSlotSpeed</c> — the function that actually writes each
///        animation slot's playback speed. We intercept it and substitute our pinned value for our
///        own actor, so every game-initiated slot (re)start (a looping idle re-arms its base slot
///        continually) is forced to the freeze instead of snapping back to 1.
///    <see cref="SetSpeed"/> also pushes the pinned speed onto the currently-active slots the
///    instant it's set, so the freeze bites immediately rather than waiting for the next slot
///    re-arm. Setting speed back to 1 clears the pin and restores the slots to normal.
///
/// <see cref="Sanitize"/> is the universal recovery: it clears BaseOverride,
/// resets speed, forces <c>CharacterModes.Normal</c> via <c>SetMode</c> (the same
/// transition the user triggered manually by mounting then dismounting), and
/// blends timeline 3 (Brio's reset) back to idle. It works whether or not we
/// were tracking the actor, so it also recovers state left behind by an earlier
/// build or by the game itself. Every stop / revert / dispose / zone-change
/// routes through it.
///
/// Same envelope as GuiseService: framework thread only, clear-not-write across
/// territory/logout (object table is rebuilt), revert on Dispose.
/// </summary>
public sealed unsafe class AnimationService : IDisposable
{
    private readonly IFramework _framework;
    private readonly IObjectTable _objects;
    private readonly IClientState _clientState;
    private readonly IPluginLog _log;

    // Hook on the container-level speed-apply call. Re-asserts a pinned freeze/slow-mo on
    // OverallSpeed each frame (see class remarks and <see cref="CalcOverallSpeedDetour"/>).
    private delegate bool CalcOverallSpeedDelegate(TimelineContainer* timeline);
    private readonly Hook<CalcOverallSpeedDelegate>? _calcSpeedHook;

    // Hook on the per-slot speed writer — the value the animator ACTUALLY plays each slot at. This
    // is the piece a single OverallSpeed hook missed: forcing this holds the freeze on a looping
    // idle that keeps re-arming its base slot (see <see cref="SetSlotSpeedDetour"/>).
    private delegate void SetSlotSpeedDelegate(ActionTimelineSequencer* seq, uint slot, float speed);
    private readonly Hook<SetSlotSpeedDelegate>? _setSlotSpeedHook;

    // Change-gated diagnostics (Principle 2: confirm the hook fires and matches the right actor
    // before trusting the freeze). Each holds the ObjectIndex we last logged a force for; -1 = none.
    // Reset when a pin is (re)set or cleared, so each freeze re-logs exactly once per detour. Demote
    // the two Information lines to Debug once the freeze is confirmed holding in the field.
    private int _calcGate = -1;
    private int _slotGate = -1;

    // Timeline 3 = normal/idle. Brio's "reset blend" target.
    private const ushort ResetBlend = 3;

    // Object indices we've driven a timeline on. Used to auto-sanitise on
    // teardown / zone-change and to surface "playing" state in the UI. It is a
    // best-effort set — Sanitize does NOT depend on membership.
    private readonly HashSet<int> _touched = [];

    // objectIndex -> playback speed we must RE-ASSERT inside the game's CalculateAndApplyOverallSpeed
    // call. The native animator resets Timeline.OverallSpeed toward 1 continuously, so a one-shot
    // SetSpeed drifts back to normal within a frame; this pins a freeze (0) or slow-mo until the
    // speed is set back to 1 (which removes the entry). Self-apply subject, same as guise.
    private readonly Dictionary<int, float> _speedPin = [];

    // objectIndex -> a FULL-timeline replay loop. The plain Loop (BaseOverride) forces the base lane,
    // which for a full gesture like Galatea Magna's open-arms plays only its LOOP portion — the
    // "awkward truncated loop" the DM flagged, skipping the intro/wind-up entirely. This instead
    // re-issues the WHOLE timeline each time it finishes (watched via the sequencer's slot ids on the
    // framework tick), so start→end plays in full on repeat. Reserved for one-shot-style gestures;
    // resident-special HOLD poses (mon_sp_X_loop, which only render while held) still use BaseOverride,
    // because replaying one would flicker it a frame at a time. Ended by Stop/Sanitize like everything.
    private sealed class ReplayLoop { public ushort Id; public bool WaitingForStart; public int Ticks; }
    private readonly Dictionary<int, ReplayLoop> _replays = [];
    // If the sequencer hasn't picked the timeline into a slot within this many ticks of us issuing it,
    // re-issue (defensive against a dropped PlayTimeline); once seen, we wait for the slot to clear.
    private const int ReplayStartTimeout = 30;

    // objectIndex -> a compound "intro then hold" gesture (the Combos buttons — Die = play the death FALL
    // once, then HOLD the lying dead_pose). This glues together a pair the DM would otherwise fire by hand
    // in sequence, which "you'd never use separately." Same slot-watch machinery as _replays: wait for the
    // intro to occupy a slot, then for it to CLEAR (finished), then clamp BaseOverride to the terminal pose
    // and re-assert it each tick so the native animator can't drift off it (dead_pose is a base-type held
    // pose, exactly like a resident-special loop — it only renders while held). Mutually exclusive with a
    // replay on one actor (PlaySequence clears any replay). Ended by Stop/Sanitize like everything.
    private sealed class PoseSequence { public ushort IntroId; public ushort HoldId; public bool WaitingForStart; public bool Holding; public int Ticks; }
    private readonly Dictionary<int, PoseSequence> _sequences = [];

    // objectIndex -> the locomotion timeline we last applied via DriveLocomotion. This is the
    // "LastAppliedAnim" of the §4b one-writer block: the single source of truth for whether the driven
    // clip CHANGED this frame (EDGE: fire once + pin) or is the same looping clip (SUSTAIN: re-assert
    // BaseOverride so the native animator can't drift it back). 0 = cleared to natural idle. Possession
    // drives this every frame while a DM wears a human puppet; cleared alongside the other per-actor
    // state on Forget/Sanitize/territory/logout so a recycled index can't inherit a stale pin.
    private readonly Dictionary<int, ushort> _locoLastApplied = [];

    // objectIndex -> the driven emote (timeline id, ConditionMode byte, mode param) we last applied via
    // DriveEmote. The emote sibling of _locoLastApplied: possession funnels a puppet emote through DriveEmote,
    // edge-gated on this so the intro isn't restarted every frame and SetMode fires only when the mode changes.
    // Present == this puppet is currently holding a driven emote; EndEmote removes it (and SetModes back to
    // Normal). Cleared alongside the other per-actor state on Forget/Sanitize/territory/logout.
    private readonly Dictionary<int, (ushort Tl, ushort Intro, byte Mode, byte Param)> _driveEmote = [];

    public AnimationService(IGameInteropProvider interop, IFramework framework, IObjectTable objects, IClientState clientState, IPluginLog log)
    {
        _framework = framework;
        _objects = objects;
        _clientState = clientState;
        _log = log;

        // Freeze/slow-mo needs BOTH hooks (Brio's pattern). A per-tick field write loses the race to
        // the native animator; the container hook holds OverallSpeed and the slot hook holds the
        // value each slot actually plays at. Log the resolved addresses so a stale CS signature (a
        // silent 0/failed resolve) is obvious in the log rather than presenting as "freeze does
        // nothing" (Principle 2: a lever that silently no-ops usually means the target was wrong).
        try
        {
            var calcAddr = TimelineContainer.Addresses.CalculateAndApplyOverallSpeed.Value;
            var slotAddr = ActionTimelineSequencer.Addresses.SetSlotSpeed.Value;
            _log.Information($"Anim: hooking CalcOverallSpeed@0x{calcAddr:X} SetSlotSpeed@0x{slotAddr:X}");

            _calcSpeedHook = interop.HookFromAddress<CalcOverallSpeedDelegate>(calcAddr, CalcOverallSpeedDetour);
            _calcSpeedHook.Enable();

            _setSlotSpeedHook = interop.HookFromAddress<SetSlotSpeedDelegate>(slotAddr, SetSlotSpeedDetour);
            _setSlotSpeedHook.Enable();
        }
        catch (Exception e)
        {
            _log.Error(e, "Anim: failed to hook speed functions; freeze/slow-mo will not hold");
        }

        _framework.Update += OnUpdate;
        _clientState.TerritoryChanged += OnTerritoryChanged;
        _clientState.Logout += OnLogout;
    }

    /// <summary>True if we've driven a timeline on this actor since the last sanitise.</summary>
    public bool IsPlaying(int objectIndex) => _touched.Contains(objectIndex);

    /// <summary>True if this actor's forced base loop is CURRENTLY <paramref name="timelineId"/> — i.e. we're
    /// actively holding that specific clip (read live from <c>Timeline.BaseOverride</c>, no shadow flag). A plain
    /// <see cref="Loop"/> pins BaseOverride and OnUpdate leaves it alone, so the field is a faithful "what's held
    /// right now" read; <see cref="Sanitize"/> zeroes it. Lets the UI expose one button that TOGGLES a held stance
    /// on/off (Draw ⇄ Sheathe weapon) without tracking a parallel bool that could drift from the actor.</summary>
    public bool IsHoldingLoop(ICharacter chara, ushort timelineId)
    {
        var n = (CSCharacter*)chara.Address;
        if (n == null || timelineId == 0) return false;
        return n->Timeline.BaseOverride == timelineId;
    }

    // Drop a lingering emote-loop CharacterMode (InPositionLoop/EmoteLoop/AnimLock left by a persistent emote
    // via PlayEmote) before a NON-emote clip takes over, so the native emote resolver stops fighting the new
    // animation. Gated on the live mode: an already-Normal actor takes no SetMode hit (just a field read), so
    // this is free in the common case. Stateless — reads the actor, no shadow flag. Called by the click-driven
    // playback entry points (not the per-frame drive loop; possession uses EndEmote for the same release).
    private static void ClearEmoteMode(CSCharacter* n)
    {
        if (IsRiding(n)) return;                    // b26: a rider keeps the mount; the pose plays on top of it
        if (n->Mode != CharacterModes.Normal) n->SetMode(CharacterModes.Normal, 0);
    }

    // b27 (DM): roll back b26's "poses play on top of the ride". The game already resolves many emotes for a rider
    // (seated greetings, waves); HDM's own poses stay off a rider rather than fight the ride or eject them. The rider
    // guards below (ClearEmoteMode / Sanitize never force Normal on a rider) stay: they only prevent a dismount.
    private bool RefuseRider(CSCharacter* n, ushort id)
    {
        if (!IsRiding(n)) return false;
        _log.Information($"Anim: timeline {id} not played: the actor is mounted (poses are off while riding).");
        return true;
    }

    /// <summary>b26: mounted or riding pillion. Poses on a rider leave the mode alone (no Normal, no AnimLock),
    /// so a pose can be played while mounted instead of being refused or knocking the ride over.</summary>
    public static bool IsRiding(CSCharacter* n) => n->Mode is CharacterModes.Mounted or CharacterModes.RidingPillion;

    /// <summary>b26: sitting in a native seated emote (/sit in a chair, /groundsit, their cpose variants).</summary>
    public static bool IsNativelySeated(ICharacter chara)
    {
        var n = (CSCharacter*)chara.Address;
        return n != null && n->Mode is CharacterModes.InPositionLoop or CharacterModes.EmoteLoop;
    }

    /// <summary>
    /// Play a timeline once, blended over the current base. Does not change Mode.
    /// Clears any held pose first: a one-shot (e.g. Battle Idle) must SUPERSEDE a held Special,
    /// not blend under it. Without clearing <c>BaseOverride</c> the held Special keeps re-asserting
    /// itself every frame and stomps the one-shot ("stuck in the special anim"); we also drop any
    /// replay/sequence tracking so <see cref="OnUpdate"/> doesn't re-issue the old loop underneath.
    /// </summary>
    public void PlayOnce(ICharacter chara, ushort timelineId)
    {
        var n = (CSCharacter*)chara.Address;
        if (n == null || RefuseRider(n, timelineId)) return;
        if (ClearEffectFirst(chara, () => PlayOnce(chara, timelineId))) return;
        NoteEffect(chara.ObjectIndex, timelineId);
        var idx = chara.ObjectIndex;
        ClearEmoteMode(n);                          // a prior persistent emote's loop mode must not fight this clip
        n->Timeline.BaseOverride = 0;
        _replays.Remove(idx);
        _sequences.Remove(idx);
        _animLocked.Remove(idx);
        n->Timeline.TimelineSequencer.PlayTimeline(timelineId);
        _touched.Add(idx);
        Bump(idx);
    }

    /// <summary>
    /// Play an EMOTE on a puppet — the emote's standing clip, the weapon posture the game performs it with,
    /// AND (for a persistent emote) the CharacterMode that makes it LOOP. This is the emote-aware path that
    /// supersedes firing the raw <c>ActionTimeline[0]</c> id blind: it mirrors ARealmRepopulated's proven
    /// spawned-NPC recipe verbatim — <c>PlayTimeline</c>, set <c>Timeline.IsWeaponDrawn</c> from the Emote
    /// sheet's <c>DrawsWeapon</c>, then <c>SetMode</c> the sheet's <c>EmoteMode.ConditionMode</c> — so /wave
    /// sheathes, a battle-flourish emote draws, and /atease actually holds its loop.
    ///
    /// Deliberately NOT the native <c>EmoteController.PlayEmote</c> (CS documents that as the non-local-
    /// player emote call): ARR — the one working spawned-NPC emote reference in the tree — drives emotes
    /// THIS way instead; its <c>PlayEmoteOption</c> carries a vtable we can't safely initialise without a
    /// live client to test; and nothing in the reference tree calls it. So the manual recipe is the crash-
    /// safe, proven choice for a puppet with no native input loop (guide Principle 1).
    ///
    /// The <c>SetMode</c> is the fix for "looped emotes play their intro then snap back to idle": a persistent
    /// emote holds its loop ONLY while the actor sits in the Emote sheet's ConditionMode (InPositionLoop /
    /// EmoteLoop, and — proven by ARR on spawned NPCs — occasionally AnimLock). This class's "keep AnimLock
    /// off an actor" rule guards the DM's OWN body (AnimLock blocks logout/movement); a PUPPET's lifecycle is
    /// controlled (Sanitize/EndEmote force Normal on teardown, despawn calls Forget), so replicating whatever
    /// ConditionMode the sheet gives — including AnimLock — is both safe and what makes /atease loop.
    /// ConditionMode 0 is a one-shot expression (/wave): we force Normal instead so a PRIOR persistent emote's
    /// loop mode can't fight it, then let it play once and blend back to idle.
    ///
    /// Clears any held BaseOverride / replay / sequence first — the same "supersede a held pose" discipline as
    /// <see cref="PlayOnce"/> — so <see cref="OnUpdate"/> can't re-assert an old loop under the emote. This is
    /// the direct-play path (self-guised or a non-driven puppet); a puppet the DM is POSSESSING routes through
    /// <see cref="DriveEmote"/> instead, so the per-frame drive loop holds the emote rather than stomping it.
    /// </summary>
    public void PlayEmote(ICharacter chara, ushort standingTimelineId, ushort introTimelineId, bool drawsWeapon, byte conditionMode, byte emoteModeParam)
    {
        var n = (CSCharacter*)chara.Address;
        if (n == null) return;
        var idx = chara.ObjectIndex;
        n->Timeline.BaseOverride = 0;
        _replays.Remove(idx);
        _sequences.Remove(idx);
        // Play the INTRO (ActionTimeline[1]) when the emote has one, not the loop clip: the SetMode-driven native
        // resolver then blends intro -> loop -> hold (HMS's ApplyEmoteFromSheet recipe). Playing the loop directly
        // SNAPS into the pose with no wind-up (the "at ease pops into position" bug). No intro (0) -> loop is the clip.
        n->Timeline.TimelineSequencer.PlayTimeline(introTimelineId > 0 ? introTimelineId : standingTimelineId);
        n->Timeline.IsWeaponDrawn = drawsWeapon;   // ARR: the emote carries its own weapon stance
        if (conditionMode != 0) n->SetMode((CharacterModes)conditionMode, emoteModeParam); // persistent emote: hold the loop
        else if (n->Mode != CharacterModes.Normal) n->SetMode(CharacterModes.Normal, 0);   // one-shot: drop any stale loop mode
        _touched.Add(idx);
    }

    /// <summary>
    /// Play an emote on the LOCAL PLAYER (self) through the game's OWN emote-execution path, so a disguised self
    /// emotes with full native fidelity — intro, loop, hold, weapon stance — exactly as if the DM had typed the
    /// slash command (the disguise reskin merely renders over it). This is the fix for "Animations-tab At Ease on a
    /// disguised self snaps / doesn't loop": the manual recipe (<see cref="PlayEmote"/>/<see cref="DriveEmote"/>) is
    /// for actors with NO native input loop; the local player HAS one, and FFXIVClientStructs documents this as THE
    /// local-player call (EmoteController.cs: "For the local player, use AgentEmote.ExecuteEmote or
    /// EmoteManager.ExecuteEmote"). <c>EmoteManager.ExecuteEmote</c> returns bool, so a decline (a locked emote, or a
    /// standing-only emote refused while seated) is observable and simply logged — we do NOT force a manual fallback,
    /// matching the game's own silent refusal (handbook §7.4a congruency: replicate the engine's gates, don't fight
    /// them). Takes the Emote sheet RowId (At Ease = 165), NOT a timeline id. Peers are left to HMS: it observes the
    /// DM's EmoteController and syncs the emote faithfully, so HDM emits no lossy one-shot report for self here.
    /// </summary>
    public bool PlaySelfEmote(ushort emoteRowId)
    {
        if (emoteRowId == 0) return false;
        var em = EmoteManager.Instance();
        if (em == null) { _log.Warning($"Anim: EmoteManager unavailable; self emote {emoteRowId} not played."); return false; }
        var ok = em->ExecuteEmote(emoteRowId, null);
        _log.Information($"Anim: self emote {emoteRowId} via native ExecuteEmote -> {(ok ? "accepted" : "declined (game refused; matching /command)")}.");
        return ok;
    }

    // The standing idle-pose ring the "Cycle pose" button walks: the default idle plus its inactive variants,
    // all foundational low-id "common" ActionTimeline rows (LocomotionData). Ordered so a press steps 3→4→5→6→3.
    private static readonly ushort[] IdlePoseCycle =
        [LocomotionData.GndIdle, LocomotionData.IdleInactive1, LocomotionData.IdleInactive2, LocomotionData.IdleInactive3];

    /// <summary>
    /// Step this puppet through the standing idle-pose VARIANTS — the DM's "Cycle pose" button, rebuilt on the
    /// proven Loop funnel after the b6 approach did nothing.
    ///
    /// b6 drove the EmoteController triplet (EmoteId@0x14 / CurrentPoseType@0x20 / CPoseState@0x21) directly. On
    /// a puppet that is INERT — the game applies a /cpose change through <c>EmoteController.SetPose</c>, which is
    /// UNMAPPED in FFXIVClientStructs (no signature), so writing the bytes alone changes nothing. That is exactly
    /// why the DM saw the pose "never advance". The true /cpose axis is therefore out of reach without that
    /// function; what IS reachable and actually renders is the game's idle-animation set as ActionTimeline rows
    /// (normal/idle + normal/idle_inactive1..3). So we cycle THOSE through <c>BaseOverride</c> + a gap-free blend —
    /// the identical path "Draw weapon"/"Die" use to HOLD a puppet pose for a set-piece. Not byte-for-byte /cpose,
    /// but real, visible standing-pose variety that holds (a puppet has no native input loop to settle it — guide
    /// Principle 1 — so the pose must be driven and held).
    ///
    /// Stateless, like <see cref="IsHoldingLoop"/>: the CURRENT variant is read live from <c>BaseOverride</c> (no
    /// shadow flag), so a press advances to the next in the ring; if the puppet is holding something else (a
    /// drawn-weapon battle idle, a special), <see cref="Array.IndexOf{T}(T[],T)"/> returns −1 and the press starts
    /// at the first idle pose — matching the button's "clears a held stance first" promise. Any replay / sequence /
    /// loco state underneath is dropped so <see cref="OnUpdate"/> can't re-issue a loop (same discipline as
    /// <see cref="PlayOnce"/>).
    /// </summary>
    public void CyclePose(ICharacter chara)
    {
        var n = (CSCharacter*)chara.Address;
        if (n == null) return;
        var idx = chara.ObjectIndex;
        ClearEmoteMode(n);                          // a prior persistent emote's loop mode must not fight the pose

        var cur = n->Timeline.BaseOverride;
        var pos = Array.IndexOf(IdlePoseCycle, cur);          // −1 when holding a non-idle clip (or nothing)
        var next = IdlePoseCycle[(pos + 1) % IdlePoseCycle.Length];

        _replays.Remove(idx);            // no replay loop underneath
        _sequences.Remove(idx);          // no compound gesture underneath
        _locoLastApplied.Remove(idx);    // drop §4b one-writer state (BaseOverride re-pinned below)

        n->Timeline.BaseOverride = next;                       // hold the pose (proven Loop funnel)
        n->Timeline.TimelineSequencer.PlayTimeline(next);      // gap-free start
        _touched.Add(idx);

        _log.Information($"Anim: obj#{idx} cpose cycle idle-timeline {cur}->{next} (ring: {string.Join(",", IdlePoseCycle)}).");
    }

    /// <summary>
    /// Loop a timeline as the forced base animation, WITHOUT locking the actor.
    /// Stays in Normal mode (see class remarks); the character keeps full agency.
    /// </summary>
    public void Loop(ICharacter chara, ushort timelineId)
    {
        var n = (CSCharacter*)chara.Address;
        if (n == null || RefuseRider(n, timelineId)) return;
        if (ClearEffectFirst(chara, () => Loop(chara, timelineId))) return;
        NoteEffect(chara.ObjectIndex, timelineId);
        ClearEmoteMode(n);                          // a prior persistent emote's loop mode must not fight this loop
        // b24: Brio's hold recipe — AnimLock BEFORE pinning. In Normal mode the game's own idle/locomotion resolver can
        // override a pinned base pose, and for some NPC poses it does (chair sit tired, sit couple 1, sit tobacco,
        // standing talk 2 never showed: same sheet, files and play path as poses that worked). AnimLock takes the actor
        // out of that resolver. Released by Sanitize (Normal) or any later PlayOnce/LoopReplay/PlaySequence
        // (ClearEmoteMode); the DM's own body is also released when they move (TickSelfLock).
        if (!IsRiding(n))
        {
            n->SetMode(CharacterModes.AnimLock, 0);
            _animLocked.Add(chara.ObjectIndex);
        }
        n->Timeline.BaseOverride = timelineId;
        n->Timeline.TimelineSequencer.PlayTimeline(timelineId); // gap-free start
        _touched.Add(chara.ObjectIndex);
        Bump(chara.ObjectIndex);
        _takeRetries.Remove(chara.ObjectIndex);
        _takeCheck[chara.ObjectIndex] = (timelineId, 0);   // b24 diagnostic: did the hold actually take?
    }

    /// <summary>
    /// Loop a timeline by REPLAYING it in full each time it ends, rather than forcing its base lane.
    /// This is the fix for full gestures (Galatea's open-arms &co.) that <see cref="Loop"/> truncates:
    /// <see cref="Loop"/>'s <c>BaseOverride</c> plays only the looping tail, so the intro/wind-up never
    /// shows and it reads as an awkward partial loop; here we let the WHOLE timeline play, watch the
    /// sequencer for it to finish, then re-issue it (<see cref="OnUpdate"/>). BaseOverride is cleared so
    /// it can't force the tail underneath. Stays in Normal mode (no lock), same as the rest.
    /// </summary>
    public void LoopReplay(ICharacter chara, ushort timelineId)
    {
        var n = (CSCharacter*)chara.Address;
        if (n == null || RefuseRider(n, timelineId)) return;
        if (ClearEffectFirst(chara, () => LoopReplay(chara, timelineId))) return;
        NoteEffect(chara.ObjectIndex, timelineId);
        var idx = chara.ObjectIndex;
        ClearEmoteMode(n);                                         // a prior persistent emote's loop mode must not fight the replay
        n->Timeline.BaseOverride = 0;                              // replay drives the full timeline; no base-lane force
        n->Timeline.TimelineSequencer.PlayTimeline(timelineId);
        _replays[idx] = new ReplayLoop { Id = timelineId, WaitingForStart = true, Ticks = 0 };
        _animLocked.Remove(idx);
        _touched.Add(idx);
        Bump(idx);
        _log.Information($"Anim: obj#{idx} replay-loop timeline {timelineId} (full-timeline re-trigger)");
    }

    /// <summary>
    /// Play a compound "intro then hold" gesture — the Combos buttons (Die = play the death FALL once,
    /// then HOLD the lying dead_pose). Fires <paramref name="introId"/> as a one-shot (BaseOverride
    /// cleared, exactly like <see cref="LoopReplay"/> so the intro plays in full), then <see cref="OnUpdate"/>
    /// watches its slot; when the intro finishes and the slot clears, it clamps <c>BaseOverride</c> to
    /// <paramref name="holdId"/> and re-asserts it each tick so the native animator can't drift off the
    /// terminal pose (dead_pose is a base-type held pose, like a resident-special loop). This glues a pair
    /// the DM would otherwise fire by hand — "you'd never use separately." Clears any replay on this actor
    /// (mutually exclusive); ended by <see cref="Stop"/>/<see cref="Sanitize"/> like everything. Normal mode
    /// throughout — no lock.
    /// </summary>
    public void PlaySequence(ICharacter chara, ushort introId, ushort holdId)
    {
        var n = (CSCharacter*)chara.Address;
        if (n == null || RefuseRider(n, introId)) return;
        if (ClearEffectFirst(chara, () => PlaySequence(chara, introId, holdId))) return;
        NoteEffect(chara.ObjectIndex, introId);
        NoteEffect(chara.ObjectIndex, holdId);
        var idx = chara.ObjectIndex;
        ClearEmoteMode(n);                                         // a prior persistent emote's loop mode must not fight the intro
        n->Timeline.BaseOverride = 0;                              // intro plays as a full one-shot; no base-lane force yet
        n->Timeline.TimelineSequencer.PlayTimeline(introId);
        _sequences[idx] = new PoseSequence { IntroId = introId, HoldId = holdId, WaitingForStart = true, Ticks = 0 };
        _replays.Remove(idx);                                      // a replay and a sequence can't co-drive one actor
        _animLocked.Remove(idx);
        _touched.Add(idx);
        Bump(idx);
        _log.Information($"Anim: obj#{idx} sequence intro {introId} -> hold {holdId}");
    }

    /// <summary>
    /// Drive ONE frame of locomotion on a piloted puppet: apply the resolved <paramref name="target"/>
    /// timeline via the §4b one-writer block — the single place that writes TimelineIds[0]/BaseOverride
    /// per frame for a driven actor. "Last writer by line-order wins" is a whole bug class, so
    /// possession funnels its per-frame animation through here and NOWHERE else.
    ///
    /// Two disciplines are baked in, both HMS scar tissue:
    ///  - LOOPING clips (walk/run/idle) are re-pinned via <c>BaseOverride</c> EVERY frame or the native
    ///    animator drifts them back — <c>PlayTimeline</c> fires the clip, <c>BaseOverride</c> holds it.
    ///  - TERMINAL one-shots (jump/dismount landing — <see cref="LocomotionData.IsLandingClip"/>) must
    ///    NOT be sustained: pinning a land clip past its ~9-frame natural length re-shows its final
    ///    knee-bend squat (the "double-squat" glitch). Fire it ONCE, release <c>BaseOverride</c>, let it
    ///    hand off to idle naturally.
    /// <paramref name="target"/>==0 means "natural idle": clear <c>BaseOverride</c> once and let the
    /// game drive. Framework thread; mirrors HMS's ResolvePuppetAnimation write block verbatim.
    /// </summary>
    public void DriveLocomotion(ICharacter chara, ushort target)
    {
        var n = (CSCharacter*)chara.Address;
        if (n == null) return;
        var idx = chara.ObjectIndex;
        var last = _locoLastApplied.TryGetValue(idx, out var l) ? l : (ushort)0;
        var targetIsLandingOneShot = target != 0 && LocomotionData.IsLandingClip(target);

        if (target != 0)
        {
            if (last != target)                                     // EDGE: the clip changed this frame
            {
                n->Timeline.BaseOverride = targetIsLandingOneShot ? (ushort)0 : target;
                n->Timeline.TimelineSequencer.PlayTimeline(target); // fire it once
                _locoLastApplied[idx] = target;
                _touched.Add(idx);
            }
            else if (!targetIsLandingOneShot)                       // SUSTAIN: re-assert the loop pin
            {
                n->Timeline.BaseOverride = target;
            }
        }
        else if (last != 0)                                         // target 0 => clear to natural idle
        {
            n->Timeline.BaseOverride = 0;
            _locoLastApplied[idx] = 0;
        }
    }

    /// <summary>
    /// Drive ONE frame of an EMOTE on a piloted puppet — the emote sibling of <see cref="DriveLocomotion"/>,
    /// and the single place possession writes an emote to a driven actor (same one-writer discipline: fold the
    /// emote INTO the drive loop's decision, never fire it alongside, or the next <c>DriveLocomotion</c> stomps
    /// it — guide Principle 1). Two phases, keyed off <see cref="_driveEmote"/> + the LIVE sequencer state:
    ///  - TRANSITION (a new/first emote): clear the loco base pin (an emote holds via Mode + re-assert, not the
    ///    base lane), fire the clip, stamp the weapon stance, and — for a PERSISTENT emote (/atease, sit) —
    ///    <c>SetMode</c> the loop mode; a one-shot (conditionMode 0) forces Normal so no stale loop mode fights it.
    ///  - RE-ASSERT ON LOSS: a puppet has no native input loop to keep an emote alive (Principle 1), so after the
    ///    intro the native resolver drops the clip back to idle — the same reassert-to-idle DriveLocomotion re-pins
    ///    against each tick. A one-time <c>SetMode</c> does NOT hold on a driven actor (the "plays a few frames then
    ///    snaps back to normal" bug), so we re-fire the loop the frame it leaves the sequencer (checked via
    ///    <see cref="SlotHasTimeline"/>, so never mid-play — no restart stutter). This is ARR's NpcAppearanceService
    ///    recipe (re-issue while the emote clip isn't actually playing) and is what makes /atease LOOP on the puppet.
    ///    PERSISTENT emotes only; a one-shot fires once in the transition and blends to idle, so /wave plays once.
    /// Feed it from the pilot's RESOLVED live emote (chat /atease mirrors onto the puppet — see PossessionService)
    /// or a chip-requested emote. Pair with <see cref="EndEmote"/> when it ends so the loop mode releases to Normal.
    /// </summary>
    public void DriveEmote(ICharacter chara, ushort timelineId, ushort introTimelineId, bool drawsWeapon, byte conditionMode, byte emoteModeParam)
    {
        var n = (CSCharacter*)chara.Address;
        if (n == null || timelineId == 0) return;
        var idx = chara.ObjectIndex;
        var have = _driveEmote.TryGetValue(idx, out var prev);
        bool transition = !have || prev.Tl != timelineId;   // a NEW emote (or first frame): the intro edge
        bool persistent = conditionMode != 0;               // sheet ConditionMode set => a looping/held emote (ARR IsRepeatingEmote)

        if (transition)
        {
            n->Timeline.BaseOverride = 0;                       // an emote holds via Mode + re-assert, not the loco base lane
            // Play the INTRO (ActionTimeline[1]) on the edge so the pose blends in; the SetMode-driven resolver hands
            // intro -> loop. Firing the loop clip directly SNAPS into position with no wind-up (the b13 "/atease pops
            // into the pose" bug). No intro (0) -> the loop is the only clip. The re-assert below keeps the LOOP alive.
            n->Timeline.TimelineSequencer.PlayTimeline(introTimelineId > 0 ? introTimelineId : timelineId);
            n->Timeline.IsWeaponDrawn = drawsWeapon;            // ARR: the emote carries its own weapon stance
            if (persistent) n->SetMode((CharacterModes)conditionMode, emoteModeParam);        // hold the loop mode
            else if (n->Mode != CharacterModes.Normal) n->SetMode(CharacterModes.Normal, 0);  // one-shot: drop a stale loop mode
            _locoLastApplied.Remove(idx);                       // force DriveLocomotion to re-fire when locomotion resumes
        }
        else if (persistent && !SlotHasTimeline(n, timelineId) && (introTimelineId == 0 || !SlotHasTimeline(n, introTimelineId)))
        {
            // RE-ASSERT ON LOSS (ARR). The native resolver dropped the clip back to idle; a puppet has no input loop
            // to keep it (Principle 1), so re-fire the LOOP the frame it leaves the sequencer. Gated on BOTH clips
            // being absent (loop AND intro) so we never cut the intro short — re-firing the loop mid-wind-up would
            // snap past it, reintroducing the very bug this fixes — and never restart mid-loop. Re-fire the LOOP, not
            // the intro, or the wind-up replays every cycle (a visible stutter). One-shots never reach here.
            if (n->Mode != (CharacterModes)conditionMode) n->SetMode((CharacterModes)conditionMode, emoteModeParam);
            n->Timeline.TimelineSequencer.PlayTimeline(timelineId);
        }
        _driveEmote[idx] = (timelineId, introTimelineId, conditionMode, emoteModeParam);
        _touched.Add(idx);
    }

    /// <summary>
    /// End a driven emote started by <see cref="DriveEmote"/>: release any emote-loop CharacterMode back to
    /// Normal (so locomotion can drive, and a persistent emote doesn't strand the puppet in InPositionLoop) and
    /// drop the edge state so <see cref="DriveLocomotion"/> re-fires its clip fresh next frame. No-op — no native
    /// call — if this actor wasn't emoting, so possession can call it unconditionally when it drops to locomotion.
    /// </summary>
    public void EndEmote(ICharacter chara)
    {
        var n = (CSCharacter*)chara.Address;
        if (n == null) return;
        var idx = chara.ObjectIndex;
        if (!_driveEmote.Remove(idx)) return;                   // wasn't emoting -> nothing to tear down
        if (n->Mode != CharacterModes.Normal) n->SetMode(CharacterModes.Normal, 0);
        _locoLastApplied.Remove(idx);                           // DriveLocomotion re-fires its clip next frame
    }

    // Framework tick: advance the two slot-watched per-actor loops. Both guards are cheap no-ops when
    // nothing is active (the common case), so this stays free until a replay or a sequence is running.
    private void OnUpdate(IFramework _)
    {
        if (_faces.Count != 0) TickFaces();
        if (_replays.Count != 0) TickReplays();
        if (_sequences.Count != 0) TickSequences();
        if (_selfWatch.Count != 0) TickSelfWatch();
        if (_animLocked.Count != 0) TickSelfLock();
        if (_takeCheck.Count != 0) TickTakeCheck();
        if (_seatWait != null) TickSeatWait();
        if (_propWaits.Count != 0) TickPropWaits();
        if (_endHolds.Count != 0) TickEndHolds();
    }

    // b28 "Hold the ending" (F-08): play a one-shot once, then pause ITS slot about two frames before the end so the actor
    // stays in the clip's final pose (a fall stays on its back) instead of blending back to idle. Runs under AnimLock so
    // the game's idle handling can't pull the actor up; moving (self), Reset, or any newer HDM animation releases it and
    // puts the slot speed back. Clip length comes from the .tmb header (PoseLibrary.ClipSeconds). The scheduler's
    // timestamp unit (seconds vs frames) is measured on the fly from how far it moves per tick, so neither is assumed.
    private sealed class EndHold { public ushort Id; public float EndSec; public int Gen; public int Slot = -1; public float LastTs = -1; public int Ticks; public bool Frozen; public bool? Frames; }
    private readonly Dictionary<int, EndHold> _endHolds = new();

    /// <summary>b34: timeline id -> clip seconds (PoseLibrary.ClipSeconds), set by Plugin; lets the IPC receiver hold a
    /// peer's ending without knowing the library.</summary>
    public Func<ushort, float>? ClipSecondsOf { get; set; }

    // b42: effects a pose's own animation spawns (touch ele shock's lightning) outlive an interrupted clip; only a rebuild
    // of the character clears them (a map change did). Track actors playing such a pose; on Sanitize, redraw them; when a
    // newer animation replaces it, redraw first and play the newer one once the character is back. Both hooks set by
    // Plugin (PoseLibrary.HasEffect, GuiseService.Redraw). Poses without effects never redraw.
    public Func<ushort, bool>? HasEffectOf { get; set; }
    public Action<int, Action?>? RedrawActor { get; set; }
    private readonly HashSet<int> _effectOn = new();

    private void NoteEffect(int idx, ushort id)
    {
        if (id != 0 && HasEffectOf?.Invoke(id) == true) _effectOn.Add(idx);
    }

    /// <summary>True when the actor still shows a previous pose's effect: it is redrawn and <paramref name="replay"/>
    /// re-issues the new animation after; the caller returns.</summary>
    private bool ClearEffectFirst(ICharacter chara, Action replay)
    {
        if (RedrawActor == null || !_effectOn.Remove(chara.ObjectIndex)) return false;
        _log.Information($"Anim: obj#{chara.ObjectIndex} clearing a pose effect (redraw) before the next animation");
        RedrawActor(chara.ObjectIndex, replay);
        return true;
    }

    public void PlayHoldEnd(ICharacter chara, ushort timelineId, float clipSeconds)
    {
        var n = (CSCharacter*)chara.Address;
        if (n == null || RefuseRider(n, timelineId)) return;
        PlayOnce(chara, timelineId);                                    // clears holds, bumps the generation
        n->SetMode(CharacterModes.AnimLock, 0);
        _animLocked.Add(chara.ObjectIndex);
        _endHolds[chara.ObjectIndex] = new EndHold { Id = timelineId, EndSec = clipSeconds, Gen = _gen.GetValueOrDefault(chara.ObjectIndex) };
    }

    private void TickEndHolds()
    {
        foreach (var idx in new List<int>(_endHolds.Keys))
        {
            var h = _endHolds[idx];
            if (_objects[idx] is not ICharacter c || c.Address == nint.Zero) { _endHolds.Remove(idx); continue; }
            var n = (CSCharacter*)c.Address;
            if (_gen.GetValueOrDefault(idx) != h.Gen) { ReleaseEndHold(idx, n); continue; }     // superseded
            if (h.Frozen) continue;
            h.Ticks++;
            var seq = &n->Timeline.TimelineSequencer;
            if (h.Slot < 0)
            {
                for (var i = 0; i < seq->TimelineIds.Length; i++) if (seq->TimelineIds[i] == h.Id) { h.Slot = i; break; }
                if (h.Slot < 0)
                {
                    if (h.Ticks % 20 == 0 && h.Ticks <= 40)          // b32: re-issue twice (a borrowed pap may still be loading)
                    {
                        seq->PlayTimeline(h.Id);
                        _log.Information($"Anim[holdend] obj#{idx} {h.Id}: not started yet, retry {h.Ticks / 20}");
                    }
                    else if (h.Ticks > 60)
                    {
                        _endHolds.Remove(idx);
                        _log.Information($"Anim[holdend] obj#{idx} {h.Id}: never started (mode={n->Mode} slots=[{seq->TimelineIds[0]},{seq->TimelineIds[1]},{seq->TimelineIds[2]}]); releasing");
                        if (n->Mode == CharacterModes.AnimLock) n->SetMode(CharacterModes.Normal, 0);   // don't leave them locked
                        _animLocked.Remove(idx);
                        _touched.Remove(idx);                                                         // clears "[animating]"
                    }
                    continue;
                }
            }
            if (seq->TimelineIds[h.Slot] != h.Id)
            {
                _log.Information($"Anim[holdend] obj#{idx} {h.Id}: ended before the freeze (last ts {h.LastTs:0.000}, end {h.EndSec:0.00}s)");
                _endHolds.Remove(idx);
                continue;
            }
            var st = seq->GetSchedulerTimeline((uint)h.Slot);
            if (st == null) continue;
            var ts = st->CurrentTimestamp;
            if (h.Frames == null && h.LastTs >= 0 && ts > h.LastTs)
                h.Frames = ts - h.LastTs > 0.1f;                                                 // ~0.5/tick = frames; ~0.017 = seconds
            h.LastTs = ts;
            if (h.Frames == null) continue;
            var end = h.Frames.Value ? h.EndSec * 30f - 2f : h.EndSec - 2f / 30f;
            if (ts < end) continue;
            seq->SetSlotSpeed((uint)h.Slot, 0f);
            h.Frozen = true;
            _log.Information($"Anim[holdend] obj#{idx} {h.Id}: holding the ending at ts {ts:0.000} ({(h.Frames.Value ? "frames" : "seconds")}, slot {h.Slot})");
        }
    }

    private void ReleaseEndHold(int idx, CSCharacter* n)
    {
        if (!_endHolds.Remove(idx, out var h)) return;
        if (h.Frozen && n != null && h.Slot >= 0) n->Timeline.TimelineSequencer.SetSlotSpeed((uint)h.Slot, 1f);
    }

    // b26: chair snap. The UI fires a native /sit on the DM, then hands us the pose to play once they're seated. We
    // wait for the seated mode plus ~0.8 s for the sit-down to land, then run it. Dropped if a newer HDM animation
    // took over, or if they sat and then stood again (moved off). If the game never seats them (no chair, refused),
    // the pose plays anyway after ~2.5 s where they stand.
    // b73 (DM: books stay shut, the fish call fish is invisible): some props are animated models with their own skeleton
    // and a clip named after the pose (the book w9002 has cbfw_base_stand_read, the fish w9091 cbfw_base_fish_call). The
    // game starts that clip on the prop when the pose starts, but a prop HDM loads in the same frame isn't there yet. So,
    // for such a prop, wait until its model is in the hand (+ a few frames for its animation file), then start the
    // pose once more. Abandoned if anything else is played on the actor meanwhile (gen) or after ~3 s.
    private sealed class PropWait { public Action Run = null!; public int Gen; public int Ticks; public int Ready; public bool Main, Off; }
    private readonly Dictionary<int, PropWait> _propWaits = new();
    public void AfterPropsLoaded(ICharacter chara, bool main, bool off, Action run)
        => _propWaits[chara.ObjectIndex] = new PropWait { Run = run, Gen = _gen.GetValueOrDefault(chara.ObjectIndex), Main = main, Off = off };
    private void TickPropWaits()
    {
        foreach (var idx in new List<int>(_propWaits.Keys))
        {
            var w = _propWaits[idx];
            if (_objects[idx] is not ICharacter c || c.Address == nint.Zero || _gen.GetValueOrDefault(idx) != w.Gen) { _propWaits.Remove(idx); continue; }
            var n = (CSCharacter*)c.Address;
            static bool Loaded(CSCharacter* n, DrawDataContainer.WeaponSlot s)
            {
                var d = n->DrawData.Weapon(s).DrawData.DrawObject;
                return d != null && ((FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase*)d)->Skeleton != null;
            }
            var ok = (!w.Main || Loaded(n, DrawDataContainer.WeaponSlot.MainHand)) && (!w.Off || Loaded(n, DrawDataContainer.WeaponSlot.OffHand));
            if (ok) w.Ready++;
            if (++w.Ticks > 180) { _propWaits.Remove(idx); _log.Information($"Anim[prop] obj#{idx}: animated prop never loaded; pose left as is"); continue; }
            if (w.Ready < 6 || w.Ticks < 12) continue;   // the old model can still be in the slot for a few frames
            _propWaits.Remove(idx);
            _log.Information($"Anim[prop] obj#{idx}: animated prop in hand after {w.Ticks} frames; starting the pose again so it animates too");
            w.Run();
        }
    }

    private sealed class SeatWait { public int Idx; public Action Run = null!; public int Gen; public int Ticks; public int Seated; }
    private SeatWait? _seatWait;
    public void AfterSeated(ICharacter chara, Action run)
        => _seatWait = new SeatWait { Idx = chara.ObjectIndex, Run = run, Gen = _gen.GetValueOrDefault(chara.ObjectIndex) };
    private void TickSeatWait()
    {
        var w = _seatWait!;
        if (_objects[w.Idx] is not ICharacter c || c.Address == nint.Zero || _gen.GetValueOrDefault(w.Idx) != w.Gen)
        { _seatWait = null; return; }
        w.Ticks++;
        if (IsNativelySeated(c)) w.Seated++;
        else if (w.Seated > 0) { _seatWait = null; _log.Information("Anim: seat snap abandoned (stood up)"); return; }
        if (w.Seated < 50 && w.Ticks < 150) return;
        _seatWait = null;
        _log.Information($"Anim: seat snap {(w.Seated > 0 ? "landed" : "timed out (no chair?)")}; playing the pose");
        w.Run();
    }

    // b24 diagnostic: ~20 frames after a hold, log whether the pose made it into a sequencer slot, the mode and the
    // pinned base. If a pose still shows nothing, this one line says whether the game rejected the timeline (not in a
    // slot) or took it and rendered nothing — the evidence the offline data couldn't give.
    private readonly Dictionary<int, (ushort Id, int Ticks)> _takeCheck = new();
    private readonly Dictionary<int, int> _takeRetries = new();
    private void TickTakeCheck()
    {
        foreach (var idx in new List<int>(_takeCheck.Keys))
        {
            var (id, ticks) = _takeCheck[idx];
            if (++ticks < 20) { _takeCheck[idx] = (id, ticks); continue; }
            _takeCheck.Remove(idx);
            if (_objects[idx] is not ICharacter c || c.Address == nint.Zero) continue;
            var n = (CSCharacter*)c.Address;
            // b32: a borrowed animation (UniversalPoses) can still be loading on the first try; the game then drops the
            // play. Re-issue it (up to twice) while it is still the pinned hold.
            if (!SlotHasTimeline(n, id) && n->Timeline.BaseOverride == id && _takeRetries.GetValueOrDefault(idx) < 2)
            {
                _takeRetries[idx] = _takeRetries.GetValueOrDefault(idx) + 1;
                n->Timeline.TimelineSequencer.PlayTimeline(id);
                _takeCheck[idx] = (id, 0);
                _log.Information($"Anim[take] obj#{idx} hold {id}: not playing yet, retry {_takeRetries[idx]}");
                continue;
            }
            _takeRetries.Remove(idx);
            _log.Information($"Anim[take] obj#{idx} hold {id}: in-slot={SlotHasTimeline(n, id)} mode={n->Mode} " +
                             $"base={n->Timeline.BaseOverride} slots=[{n->Timeline.TimelineSequencer.TimelineIds[0]}," +
                             $"{n->Timeline.TimelineSequencer.TimelineIds[1]},{n->Timeline.TimelineSequencer.TimelineIds[2]}]");
        }
    }

    // ---- b24: the DM's OWN body vs. sync -----------------------------------------------------------------
    // The local player has the game's own idle/input handling (Principle 1); a copy of it on a peer's screen does
    // not. Two consequences, handled here: (1) a looping one-shot (e.g. event_sit_eat_sequence, IsLoop) ends on the
    // DM's screen but would loop forever on peers — so when it ends HERE we tell peers to settle to idle; (2) an
    // AnimLock hold on the DM's own body would ignore their movement keys — so moving releases it.

    // Every HDM animation call on an actor bumps its generation; a watch is void once a newer call took over.
    private readonly Dictionary<int, int> _gen = new();
    private void Bump(int idx) => _gen[idx] = _gen.GetValueOrDefault(idx) + 1;

    private readonly HashSet<int> _animLocked = new();
    private sealed class OneShotWatch { public ushort Id; public int Gen; public bool Started; public int Ticks; }
    private readonly Dictionary<int, OneShotWatch> _selfWatch = new();
    private const float MoveReleaseSpeed = 0.15f;   // yalms/s on the MoveController forward axis

    /// <summary>Raised when a one-shot the DM fired on their OWN body has ended there (finished, or ended by the
    /// game's own handling) and no newer HDM animation replaced it. The UI reports a settle-to-idle to peers.</summary>
    public event Action<ICharacter>? SelfOneShotEnded;

    /// <summary>Raised when the DM's own AnimLock hold was released because they started moving.</summary>
    public event Action<ICharacter>? SelfReleasedByMovement;

    /// <summary>Watch a one-shot just fired on the DM's own body (see <see cref="SelfOneShotEnded"/>).</summary>
    public void WatchSelfOneShot(ICharacter chara, ushort timelineId)
    {
        if (_objects.LocalPlayer is not { } me || me.ObjectIndex != chara.ObjectIndex) return;
        _selfWatch[chara.ObjectIndex] = new OneShotWatch { Id = timelineId, Gen = _gen.GetValueOrDefault(chara.ObjectIndex) };
    }

    private void TickSelfWatch()
    {
        foreach (var idx in new List<int>(_selfWatch.Keys))
        {
            if (_objects[idx] is not ICharacter c || c.Address == nint.Zero) { _selfWatch.Remove(idx); continue; }
            var w = _selfWatch[idx];
            if (_gen.GetValueOrDefault(idx) != w.Gen) { _selfWatch.Remove(idx); continue; }   // superseded
            w.Ticks++;
            var active = SlotHasTimeline((CSCharacter*)c.Address, w.Id);
            if (!w.Started)
            {
                if (active) { w.Started = true; w.Ticks = 0; }
                else if (w.Ticks > ReplayStartTimeout * 3) _selfWatch.Remove(idx);           // never started: nothing to settle
                continue;
            }
            if (active) continue;
            _selfWatch.Remove(idx);
            _log.Debug($"Anim: self one-shot {w.Id} ended on obj#{idx}; settling peers to idle");
            SelfOneShotEnded?.Invoke(c);
        }
    }

    // b26: is the player pressing a movement input right now? AnimLock freezes the MoveController (b24 read its speed,
    // which therefore never rose), so read the input layer: the movement/jump keybinds (respects rebinds; the game
    // doesn't set them while typing in chat) and the gamepad left stick. Returns what fired, for the log; "" = none.
    private static readonly InputId[] MoveInputs =
        [InputId.MOVE_FORE, InputId.MOVE_BACK, InputId.MOVE_LEFT, InputId.MOVE_RIGHT,
         InputId.MOVE_STRIFE_L, InputId.MOVE_STRIFE_R, InputId.JUMP];
    private static string MoveInputHeld()
    {
        var ui = UIInputData.Instance();
        if (ui == null) return "";
        foreach (var id in MoveInputs)
            if (ui->IsInputIdDown(id) || ui->IsInputIdHeld(id)) return id.ToString();
        var pad = ui->GamepadInputs;
        if (Math.Abs(pad.LeftStickX) > 40 || Math.Abs(pad.LeftStickY) > 40) return "left stick";
        return "";
    }

    private void TickSelfLock()
    {
        if (_objects.LocalPlayer is not { } me || !_animLocked.Contains(me.ObjectIndex) || me.Address == nint.Zero) return;
        var n = (CSCharacter*)me.Address;
        if (n->Mode != CharacterModes.AnimLock) { _animLocked.Remove(me.ObjectIndex); return; }    // something else moved us on
        var input = MoveInputHeld();
        var fwd = 0f;
        if (input.Length == 0 && (!TryReadMoveIntent(n, out fwd, out _) || MathF.Abs(fwd) < MoveReleaseSpeed)) return;
        _log.Information($"Anim: DM moved ({(input.Length > 0 ? input : $"fwd {fwd:0.00}")}) — releasing their held pose");
        Sanitize(me);
        SelfReleasedByMovement?.Invoke(me);
    }

    // Drive the full-timeline replay loops. For each, watch whether the requested timeline is still
    // occupying a sequencer slot: once it clears (the gesture finished and the game blended back), we
    // re-issue it so start→end plays again. A freshly-issued replay waits for the slot to pick it up
    // first (so we don't mistake "not started yet" for "already finished"), with a timeout re-issue as
    // a safety net.
    private void TickReplays()
    {
        foreach (var idx in new List<int>(_replays.Keys))
        {
            var go = _objects[idx];
            if (go is not ICharacter c || c.Address == nint.Zero) { _replays.Remove(idx); continue; }
            var n = (CSCharacter*)c.Address;
            var st = _replays[idx];
            st.Ticks++;
            var active = SlotHasTimeline(n, st.Id);
            if (st.WaitingForStart)
            {
                if (active) { st.WaitingForStart = false; st.Ticks = 0; }
                else if (st.Ticks >= ReplayStartTimeout)
                { n->Timeline.TimelineSequencer.PlayTimeline(st.Id); st.Ticks = 0; }
            }
            else if (!active)
            {
                n->Timeline.TimelineSequencer.PlayTimeline(st.Id); // finished — play the whole thing again
                st.WaitingForStart = true;
                st.Ticks = 0;
            }
        }
    }

    // Drive the compound "intro then hold" gestures (Combos). Three phases per actor, all watched off the
    // same sequencer-slot signal as the replays: (1) WaitingForStart — wait for the intro (the fall) to
    // occupy a slot, re-issuing on timeout so a dropped PlayTimeline can't strand it; (2) playing — wait
    // for the intro's slot to CLEAR (the fall finished); when it does, clamp BaseOverride to the terminal
    // hold pose and blend it in; (3) Holding — re-assert BaseOverride each tick so the native animator
    // can't drift off the lying dead_pose (a base-type held pose, exactly like a resident-special loop).
    private void TickSequences()
    {
        foreach (var idx in new List<int>(_sequences.Keys))
        {
            var go = _objects[idx];
            if (go is not ICharacter c || c.Address == nint.Zero) { _sequences.Remove(idx); continue; }
            var n = (CSCharacter*)c.Address;
            var s = _sequences[idx];

            if (s.Holding)
            {
                n->Timeline.BaseOverride = s.HoldId;               // hold the terminal pose against native drift
                continue;
            }

            s.Ticks++;
            var introActive = SlotHasTimeline(n, s.IntroId);
            if (s.WaitingForStart)
            {
                if (introActive) { s.WaitingForStart = false; s.Ticks = 0; }
                else if (s.Ticks >= ReplayStartTimeout)
                { n->Timeline.TimelineSequencer.PlayTimeline(s.IntroId); s.Ticks = 0; }
            }
            else if (!introActive)
            {
                // The fall finished — clamp to the lying pose and blend it in (gap-free handoff to the hold).
                if (!IsRiding(n))
                {
                    n->SetMode(CharacterModes.AnimLock, 0);       // b24: hold under AnimLock, as Loop does
                    _animLocked.Add(idx);
                }
                n->Timeline.BaseOverride = s.HoldId;
                n->Timeline.TimelineSequencer.PlayTimeline(s.HoldId);
                s.Holding = true;
            }
        }
    }

    /// <summary>True if the given timeline id currently occupies any sequencer slot (i.e. it's still playing).</summary>
    private static bool SlotHasTimeline(CSCharacter* n, ushort id)
    {
        var ids = n->Timeline.TimelineSequencer.TimelineIds;
        for (var i = 0; i < ids.Length; i++)
            if (ids[i] == id) return true;
        return false;
    }

    /// <summary>
    /// Set playback speed (1.0 = normal, 0 = freeze-frame, &gt;1 = fast). A non-1 speed is
    /// PINNED and re-asserted inside the game's speed-apply call (<see cref="CalcOverallSpeedDetour"/>)
    /// because the native animator resets OverallSpeed toward 1 each frame; 1.0 clears the pin and
    /// lets the game drive normally again. The immediate write here gives instant feedback; the hook
    /// keeps it from drifting back.
    /// </summary>
    public void SetSpeed(ICharacter chara, float speed)
    {
        var n = (CSCharacter*)chara.Address;
        if (n == null) return;
        n->Timeline.OverallSpeed = speed;
        var idx = chara.ObjectIndex;
        if (speed == 1f)
        {
            _speedPin.Remove(idx);
            ForceActiveSlots(n, 1f); // restore normal playback on the slots immediately
        }
        else
        {
            _speedPin[idx] = speed;
            _touched.Add(idx);
            ForceActiveSlots(n, speed); // bite the freeze/slow-mo this frame, not on next slot re-arm
        }
        _calcGate = _slotGate = -1; // let each detour re-log one confirmation line for this change
    }

    /// <summary>Push a playback speed onto every currently-active animation slot right now, so a
    /// freeze/slow-mo (or the return to 1.0) takes visible effect the instant it's dialed in instead
    /// of waiting for the game to next re-arm a slot. The <see cref="SetSlotSpeedDetour"/> keeps it
    /// pinned afterward.</summary>
    private static void ForceActiveSlots(CSCharacter* n, float speed)
    {
        var seq = &n->Timeline.TimelineSequencer;
        var ids = seq->TimelineIds;
        for (uint slot = 0; slot < ids.Length; slot++)
            if (ids[(int)slot] != 0)
                seq->SetSlotSpeed(slot, speed);
    }

    /// <summary>True if this actor's animation is pinned frozen (speed 0) — the UI freeze toggle reads this.</summary>
    public bool IsFrozen(int objectIndex) => _speedPin.TryGetValue(objectIndex, out var s) && s == 0f;

    // Re-assert pinned playback speeds at the exact point the game applies them. The native
    // animator recomputes OverallSpeed (normally toward 1) and applies it to every slot in this
    // call each frame; re-writing our pinned value AFTER Original() is what makes a freeze (0) or
    // slow-mo actually hold — a per-framework-tick write executes at the wrong point and is
    // overwritten before the animation advances. Keyed by ObjectIndex (the handle SetSpeed pins
    // under, read here off the container's OwnerObject). Returns true when we changed the speed so
    // the game re-propagates it to the slots. Cheap: the pin dictionary is empty in the common case.
    private bool CalcOverallSpeedDetour(TimelineContainer* timeline)
    {
        var result = _calcSpeedHook!.Original(timeline);
        if (_speedPin.Count != 0)
        {
            var owner = timeline->OwnerObject;
            if (owner != null && _speedPin.TryGetValue(owner->GameObject.ObjectIndex, out var pinned))
            {
                timeline->OverallSpeed = pinned;
                int idx = owner->GameObject.ObjectIndex;
                if (idx != _calcGate) { _calcGate = idx; _log.Information($"Anim: CalcOverallSpeed forcing obj#{idx} -> {pinned}"); }
                return true;
            }
        }
        return result;
    }

    // Substitute our pinned freeze/slow-mo for the speed the game is about to write to a slot, for
    // OUR actor only. This is the hook that actually holds a freeze: a looping idle continually
    // re-arms its base slot at speed 1, and without this the animation snaps straight back to full
    // speed a frame after we pin OverallSpeed (the "Galatea Magna still bobs" bug). Cheap: the pin
    // dictionary is empty in the common case, so we pass through untouched.
    private void SetSlotSpeedDetour(ActionTimelineSequencer* seq, uint slot, float speed)
    {
        var final = speed;
        if (_speedPin.Count != 0 && seq != null)
        {
            var parent = seq->Parent;
            if (parent != null && _speedPin.TryGetValue(parent->GameObject.ObjectIndex, out var pinned))
            {
                final = pinned;
                int idx = parent->GameObject.ObjectIndex;
                if (idx != _slotGate) { _slotGate = idx; _log.Information($"Anim: SetSlotSpeed forcing obj#{idx} -> {pinned}"); }
            }
        }
        _setSlotSpeedHook!.Original(seq, slot, final);
    }

    /// <summary>
    /// Force the actor all the way back to a clean, unlocked idle — the "unstick"
    /// hammer and the post-animation sanitiser. Independent of tracking, so it
    /// recovers a character stuck by a previous build. Also aliased as <see cref="Stop"/>.
    /// </summary>
    public void Sanitize(ICharacter chara)
    {
        var n = (CSCharacter*)chara.Address;
        if (n == null) return;

        n->Timeline.BaseOverride = 0;           // stop forcing any base animation
        n->Timeline.OverallSpeed = 1f;          // undo freeze/slow-mo
        var riding = IsRiding(n);
        if (!riding) n->SetMode(CharacterModes.Normal, 0);   // exit AnimLock / any special mode (b26: never dismount)
        if (!riding) n->Timeline.TimelineSequencer.PlayTimeline(ResetBlend); // blend to idle (a rider's mount drives its own)

        ReleaseEndHold(chara.ObjectIndex, n);   // b28: un-pause a held ending's slot
        if (HasFace(chara.ObjectIndex)) StartClearFace(n, chara.ObjectIndex);   // b63: Reset to Normal clears the face too
        var hadEffect = _effectOn.Remove(chara.ObjectIndex);   // b42: redraw away the pose's own effect below
        _speedPin.Remove(chara.ObjectIndex);    // stop the freeze pin re-asserting after an unstick
        _replays.Remove(chara.ObjectIndex);     // stop any full-timeline replay loop
        _sequences.Remove(chara.ObjectIndex);   // stop any compound intro->hold gesture
        _locoLastApplied.Remove(chara.ObjectIndex); // drop the §4b one-writer state (BaseOverride cleared above)
        _driveEmote.Remove(chara.ObjectIndex);   // drop the driven-emote edge state (SetMode Normal issued above)
        _touched.Remove(chara.ObjectIndex);
        _animLocked.Remove(chara.ObjectIndex);
        _selfWatch.Remove(chara.ObjectIndex);
        Bump(chara.ObjectIndex);
        _calcGate = _slotGate = -1;             // a later freeze re-logs its confirmation lines
        _log.Information($"Anim: obj#{chara.ObjectIndex} sanitised to Normal");
        if (hadEffect && RedrawActor != null)
        {
            _log.Information($"Anim: obj#{chara.ObjectIndex} clearing a pose effect (redraw)");
            RedrawActor(chara.ObjectIndex, null);
        }
    }

    // ---- b63 facial expressions: the face lane -----------------------------------------------------------------
    // A face clip (facial/pose*) plays on its own sequencer slot while the body does anything else. Play it with
    // PlayTimeline, note next frame which slot it landed on (logged once: the in-game answer to "which slot?"), and
    // while held re-play it whenever that slot stops showing it (an emote's own face, blinking logic...). Clearing
    // plays the straight face for ~30 frames, then empties the slot so the game's own face returns (a bare clear can
    // leave some expressions stuck). Independent of the body: body plays and _gen bumps never touch it.
    private sealed class FaceHold { public ushort Id; public bool Hold; public int Slot = -1; public ushort Seen; public int Ticks; public int Replays; public int Tries; public bool Clearing; }
    private readonly Dictionary<int, FaceHold> _faces = new();
    private const ushort StraightFace = 604;   // facial/pose/base
    private const int DefaultFaceSlot = 2;

    /// <summary>True while HDM holds (or is clearing) an expression on this actor.</summary>
    public bool HasFace(int objectIndex) => _faces.TryGetValue(objectIndex, out var f) && !f.Clearing;

    public void PlayFace(ICharacter chara, ushort id, bool hold)
    {
        var n = (CSCharacter*)chara.Address;
        if (n == null || id == 0) return;
        n->Timeline.TimelineSequencer.PlayTimeline(id);
        _faces[chara.ObjectIndex] = new FaceHold { Id = id, Hold = hold };
        _touched.Add(chara.ObjectIndex);
        _log.Information($"Anim[face] obj#{chara.ObjectIndex} play {id} ({(hold ? "held" : "once")})");
    }

    public void ClearFace(ICharacter chara)
    {
        var n = (CSCharacter*)chara.Address;
        if (n == null) return;
        StartClearFace(n, chara.ObjectIndex);
    }

    private void StartClearFace(CSCharacter* n, int idx)
    {
        var slot = _faces.TryGetValue(idx, out var f) && f.Slot >= 0 ? f.Slot : DefaultFaceSlot;
        n->Timeline.TimelineSequencer.PlayTimeline(StraightFace);
        _faces[idx] = new FaceHold { Id = StraightFace, Slot = slot, Clearing = true };
    }

    private void TickFaces()
    {
        foreach (var idx in new List<int>(_faces.Keys))
        {
            var f = _faces[idx];
            if (_objects[idx] is not ICharacter c || c.Address == nint.Zero) { _faces.Remove(idx); continue; }
            var n = (CSCharacter*)c.Address;
            var seq = &n->Timeline.TimelineSequencer;
            var ids = seq->TimelineIds;
            f.Ticks++;
            if (f.Clearing)
            {
                if (f.Ticks < 30) continue;
                seq->SetSlotTimeline((uint)f.Slot, 0);
                _faces.Remove(idx);
                _log.Information($"Anim[face] obj#{idx} cleared (slot {f.Slot} emptied after the straight face)");
                continue;
            }
            if (f.Slot < 0)
            {
                for (var i = 0; i < ids.Length; i++) if (ids[i] == f.Id) { f.Slot = i; f.Seen = f.Id; break; }
                var all = new StringBuilder();
                for (var i = 0; i < ids.Length; i++) if (ids[i] != 0) all.Append($" [{i}]={ids[i]}");
                if (f.Slot >= 0)
                    _log.Information($"Anim[face] obj#{idx} {f.Id} landed on slot {f.Slot} after {f.Ticks} frames ({f.Tries} re-plays); slots:{all} mode={n->Mode} base={n->Timeline.BaseOverride}");
                // b64 (DM: some expressions play "on and off"): face clips load on demand, and the game drops a play
                // whose file isn't loaded yet (the b32 pose lesson). Re-play every 8 frames until it shows, ~2 s max.
                else if (f.Ticks >= 120)
                {
                    _log.Information($"Anim[face] obj#{idx} {f.Id} never showed after {f.Tries} re-plays; slots:{all}. Dropping (this face may not have it)");
                    _faces.Remove(idx);
                }
                else if (f.Ticks % 8 == 0)
                {
                    seq->PlayTimeline(f.Id);
                    f.Tries++;
                }
                continue;
            }
            if (ids[f.Slot] == f.Seen) continue;
            if (!f.Hold) { _faces.Remove(idx); continue; }     // a one-shot finished: the game's face is back
            seq->PlayTimeline(f.Id);                             // held: take the face back
            f.Replays++;
            if (f.Replays is 1 or 10 or 100 or 1000)
                _log.Information($"Anim[face] obj#{idx} {f.Id} re-played x{f.Replays} (slot {f.Slot} showed {ids[f.Slot]})");
        }
    }

    /// <summary>UI-facing alias for <see cref="Sanitize"/>.</summary>
    public void Stop(ICharacter chara) => Sanitize(chara);

    /// <summary>Drop ALL tracking for an object index WITHOUT any native calls — the teardown twin of
    /// <see cref="Sanitize"/> for when the object is about to vanish (a puppet being despawned). Sanitize
    /// issues member calls (PlayTimeline/SetMode) on the actor; that's wrong to do on an object we're
    /// deleting this same tick, and pointless. This just forgets the actor from the per-frame loops
    /// (speed pin, replay loop) and the touched/playing set, so a RECYCLED index can't inherit a stale
    /// freeze or replay from <see cref="OnUpdate"/>. Mirrors GuiseService/HumanGuise.Forget; SpawnService
    /// calls all three before it frees a puppet's slot.</summary>
    public void Forget(int objectIndex)
    {
        _speedPin.Remove(objectIndex);
        _replays.Remove(objectIndex);
        _sequences.Remove(objectIndex);
        _locoLastApplied.Remove(objectIndex);
        _driveEmote.Remove(objectIndex);
        _touched.Remove(objectIndex);
        _animLocked.Remove(objectIndex);
        _selfWatch.Remove(objectIndex);
        _endHolds.Remove(objectIndex);
        _effectOn.Remove(objectIndex);
        _faces.Remove(objectIndex);
    }

    /// <summary>
    /// One-shot diagnostic: log a full snapshot of this actor's animation + movement-intent state at the
    /// current instant (Information level). Built for the "demihuman mobs slide, then stick in a walk loop"
    /// report — trigger it WHILE the loop is stuck (that state persists, so a one-shot catches it) to read,
    /// in two lines:
    ///  - whether HDM is forcing anything (BaseOverride / a speed pin / a replay loop) or it's purely
    ///    the game's native locomotion on the swapped skeleton — the DM already found "unstick" doesn't
    ///    clear it, which points at the game; this confirms BaseOverride==0 and no pin at the same instant;
    ///  - which timeline ids currently occupy the sequencer slots (is a walk/run timeline still resident?);
    ///  - the MoveController movement INTENT — forward speed + heading, the authoritative lag-free signal
    ///    (skill Movement §: read the controller, don't difference position). A stuck walk with fwdSpeed≈0
    ///    is the classic stop-late residual; a slide is position moving with NO locomotion timeline in a slot.
    /// Reads only; framework thread. The MoveController floats are functionally-mapped raw offsets, guarded
    /// by the CS-typed <c>OwnerObject</c> self-check (a wrong base prints "unverified", never garbage).
    /// <paramref name="tag"/> lets the caller stamp the guise identity (skeleton / ModelChara) it knows.
    /// </summary>
    public void DumpTimelineState(ICharacter chara, string tag = "diag")
    {
        var n = (CSCharacter*)chara.Address;
        if (n == null) { _log.Information($"Anim[{tag}]: null character — nothing to dump."); return; }

        var idx = chara.ObjectIndex;
        // Non-zero sequencer slots (slot 0 = active/loop, 1 = intro/start). Mirror SlotHasTimeline's access
        // path exactly so we read the same live buffer without copying the sequencer struct.
        var ids = n->Timeline.TimelineSequencer.TimelineIds;
        var slots = new StringBuilder();
        for (var i = 0; i < ids.Length; i++)
            if (ids[i] != 0) slots.Append($" [{i}]={ids[i]}");
        if (slots.Length == 0) slots.Append(" (all idle)");

        var pin = _speedPin.TryGetValue(idx, out var p) ? p.ToString("0.##") : "none";
        var replay = _replays.TryGetValue(idx, out var r) ? r.Id.ToString() : "none";
        var seq = _sequences.TryGetValue(idx, out var sq) ? $"{sq.IntroId}->{sq.HoldId}{(sq.Holding ? "(hold)" : "")}" : "none";

        _log.Information(
            $"Anim[{tag}] obj#{idx}: Mode={n->Mode}/{n->ModeParam} BaseOverride={n->Timeline.BaseOverride} " +
            $"OverallSpeed={n->Timeline.OverallSpeed:0.##} slots:{slots}");
        _log.Information(
            $"Anim[{tag}] obj#{idx}: HDM-driving[ speedPin={pin} replay={replay} seq={seq} touched={_touched.Contains(idx)} ]  {ReadMoveIntent(n)}");
    }

    /// <summary>
    /// Read the MoveController's functionally-mapped movement INTENT — forward speed (MoveController+0x1C8,
    /// yalms/s; 0 at rest, ramps on key press) and active heading (+0x1D0, radians). Lag-free: written the
    /// instant input is applied, UPSTREAM of position integration (skill Movement §), so it is readable
    /// WITHOUT the body committing the displacement — the primitive the clean, DM-static possession drives
    /// from (docs/HDM-possession-clean-decouple-brief.md). Returns false with zeroed outs if the base can't be
    /// certified: the CS-typed OwnerObject (MoveController+0x3E0) must point back at this character, else the
    /// raw offsets are unreliable — one known-field check certifies the base rather than reading garbage
    /// (Principle 2). In-bounds reads inside a live embedded value-struct: crash-safe on the framework thread.
    /// </summary>
    public static bool TryReadMoveIntent(CSCharacter* n, out float fwdSpeed, out float heading)
    {
        fwdSpeed = 0f;
        heading = 0f;
        if (n == null) return false;
        var mc = &n->MoveController;
        if ((nint)mc->OwnerObject != (nint)n) return false; // base unverified — offsets unreliable
        fwdSpeed = *(float*)((byte*)mc + 0x1C8);
        heading  = *(float*)((byte*)mc + 0x1D0);
        return true;
    }

    // String form for the diagnostic dump: the same certified read, formatted (or the unverified reason).
    private static string ReadMoveIntent(CSCharacter* n)
    {
        if (TryReadMoveIntent(n, out var fwd, out var heading))
            return $"move: fwdSpeed={fwd:0.###} heading={heading:0.###}";
        var mc = &n->MoveController;
        return $"move: (base unverified — OwnerObject=0x{(nint)mc->OwnerObject:X} != char 0x{(nint)n:X})";
    }

    /// <summary>Sanitise every tracked actor whose object is still live.</summary>
    public void SanitizeAll()
    {
        foreach (var idx in new List<int>(_touched))
        {
            var go = _objects[idx];
            if (go is ICharacter c && c.Address != nint.Zero)
                Sanitize(c);
            else
                _touched.Remove(idx);
        }
    }

    // The object table is rebuilt across a territory change, but the LOCAL player
    // persists — and if it were left mid-override it would carry a forced
    // animation (or, from an old build, an AnimLock) into the new zone. Clean the
    // local actor with plain field/mode writes (safe mid-transition; we skip the
    // PlayTimeline member call here), then drop all tracking since puppet pointers
    // are now stale.
    private void OnTerritoryChanged(uint _) => SanitizeLocalThenClear();

    // On logout the character despawns and the server re-materialises true state
    // on next login — clear tracking, write nothing.
    private void OnLogout(int type, int code) { _touched.Clear(); _speedPin.Clear(); _replays.Clear(); _sequences.Clear(); _locoLastApplied.Clear(); _driveEmote.Clear(); _calcGate = _slotGate = -1; }

    private void SanitizeLocalThenClear()
    {
        try
        {
            var lp = _objects.LocalPlayer;
            if (lp != null && lp.Address != nint.Zero && _touched.Contains(lp.ObjectIndex))
            {
                var n = (CSCharacter*)lp.Address;
                n->Timeline.BaseOverride = 0;
                n->Timeline.OverallSpeed = 1f;
                n->Mode = CharacterModes.Normal; // raw field write — no member call mid-zone
                n->ModeParam = 0;
            }
        }
        catch (Exception e) { _log.Error(e, "Anim: territory sanitise failed"); }
        _touched.Clear();
        _speedPin.Clear();
        _replays.Clear();
        _sequences.Clear();
        _locoLastApplied.Clear();
        _driveEmote.Clear();
        _calcGate = _slotGate = -1;
    }

    public void Dispose()
    {
        try { SanitizeAll(); }
        catch (Exception e) { _log.Error(e, "Anim: SanitizeAll on dispose failed"); }
        _framework.Update -= OnUpdate;
        _calcSpeedHook?.Disable();
        _calcSpeedHook?.Dispose();
        _setSlotSpeedHook?.Disable();
        _setSlotSpeedHook?.Dispose();
        _clientState.TerritoryChanged -= OnTerritoryChanged;
        _clientState.Logout -= OnLogout;
    }
}
