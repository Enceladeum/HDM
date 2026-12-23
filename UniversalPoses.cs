using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Dalamud.Interface.ImGuiNotification;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Penumbra.Api.Helpers;
using Penumbra.Api.IpcSubscribers;

namespace HDM;

/// <summary>
/// b33 (experimental): play every NPC event pose on every adult human body.
///
/// The game ships many event poses only for some bodies (adjust cap: male Midlander + male Elezen; ground rest 3: female
/// Miqo'te only), and its own fallback to another body is inconsistent (lying suffering falls back for female Au Ra,
/// crying on the ground does not), so on many bodies a pose silently does nothing. Human skeletons share bone names, so
/// another body's file plays fine; animation mods have copied paps across races this way for years.
///
/// Why Penumbra (b31/b32 tried without it): timeline paps are NOT loaded through CharacterBase.ResolvePapPath. They go
/// through six "motion pack" loaders (LoadAlwaysResidentMotionPacks, LoadMotionPacks, ...) with GetResourceAsync
/// INLINED - no call to hook. Penumbra redirects them by patching those functions' machine code (its PapRewriter).
/// Doing the same ourselves means patching the very instructions Penumbra patches on every client: a real crash, and
/// it can't coexist with Penumbra. So HDM hands Penumbra game-path SWAPS (missing body path -> donor body path) as one
/// temporary mod applied to all collections, removed on unload (b59: plus refitted files, see Refit). Every
/// client running HDM registers the same swaps, so peers (HMS mirrors, puppets) see ported poses too.
///
/// HDM's second Penumbra use (the first: RedrawObject on a Human-guise revert, see PenumbraIpc), deliberate, as the
/// only route that reaches these loads.
/// </summary>
public sealed class UniversalPoses : IDisposable
{
#if HDM_TESTING
    private const string Tag = "HDMT.UniversalPoses";   // b62: HDMT co-loads beside prod HDM; one tag let each replace or remove the other's mod
#else
    private const string Tag = "HDM.UniversalPoses";
#endif
    private const int Priority = -100;   // below any temporary mod a user or sync tool might add for the same path
    private static readonly int[] Bodies =
        [101, 201, 301, 401, 501, 601, 701, 801, 901, 1001, 1101, 1201, 1301, 1401, 1501, 1601, 1701, 1801];

    private readonly IFramework _framework;
    private readonly IDataManager _data;
    private readonly IPluginLog _log;
    private readonly INotificationManager? _notifications;
    private readonly Configuration _config;
    private readonly PoseLibrary _poses;
    private readonly AddTemporaryModAll _add;
    private readonly RemoveTemporaryModAll _remove;
    private readonly EventSubscriber _penumbraReady;
    private readonly Dictionary<int, int[]> _donorOrder = new();
    private readonly Dictionary<(int Body, string Key), int> _donorOf = new();

    private Dictionary<string, string>? _swaps;           // built once, in the background
    private bool _registered;
    private bool _disposed;
    private string _refitDir;
    private readonly string _oldRefitDir;
    private readonly GetModDirectory _modDir;
    private readonly HashSet<(int Body, string Key)> _refitted = new();
#if HDM_TESTING
    private const string RefitFolder = "HDMT borrowed poses";
#else
    private const string RefitFolder = "HDM borrowed poses";
#endif

    /// <summary>b59: refitted animations on disk (count, bytes) once the background pass is done.</summary>
    public (int Files, long Bytes) RefitCache { get; private set; }
    /// <summary>b59: true while the cross-build refits are still being generated.</summary>
    public bool Refitting { get; private set; } = true;

    public UniversalPoses(IDalamudPluginInterface pi, IFramework framework, IDataManager data, IPluginLog log,
                          Configuration config, PoseLibrary poses, INotificationManager? notifications = null)
    {
        _framework = framework; _data = data; _log = log; _config = config; _poses = poses; _notifications = notifications;
#if HDM_TESTING
        // b83: HDMT and prod HDM share one config folder when co-loaded, and both ran this pass on the same cache at
        // load (manifest.tsv locked by the other copy). A test build may also carry a different pose list, and each
        // copy would delete the other's files. The test build keeps its own cache.
        _oldRefitDir = Path.Combine(pi.ConfigDirectory.FullName, "refit-hdmt");
#else
        _oldRefitDir = Path.Combine(pi.ConfigDirectory.FullName, "refit");
#endif
        _refitDir = _oldRefitDir;
        _modDir = new GetModDirectory(pi);
        _add = new AddTemporaryModAll(pi);
        _remove = new RemoveTemporaryModAll(pi);
        // Penumbra (re)loaded after us: its temporary mods start empty, so register again.
        _penumbraReady = Initialized.Subscriber(pi, () => _framework.RunOnFrameworkThread(() => { _registered = false; Apply(); }));
        foreach (var b in Bodies) _donorOrder[b] = BuildOrder(b);
        config.UniversalPoses = true;   // b72 (DM): a stock feature, always on; an old saved "off" no longer applies
        _poses.Universal = config.UniversalPoses;
        Task.Run(Build);
    }

    /// <summary>True while the swaps are registered with Penumbra.</summary>
    public bool Active => _registered;

    /// <summary>How many (body, pose) pairs are borrowed.</summary>
    public int Rewrites => _swaps?.Count ?? 0;

    /// <summary>Why it isn't active, for the Config line.</summary>
    public string Status { get; private set; } = "building the list";


    private void Build()
    {
        try
        {
            var swaps = new Dictionary<string, string>(StringComparer.Ordinal);
            var donors = new Dictionary<(int, string), int>();
            var refits = new List<(int Body, string Key, IReadOnlyList<int> Have)>();
            var rigs = new Dictionary<int, PapRetarget.Rig>();
            var sklHash = new Dictionary<int, string>();
            foreach (var b in Bodies)
            {
                var d = _data.GetFile($"chara/human/c{b:D4}/skeleton/base/b0001/skl_c{b:D4}b0001.sklb")?.Data;
                if (d == null) continue;
                rigs[b] = PapRetarget.Rig.Load(d);
                sklHash[b] = Hash(d);
            }
            // b60 (DM: aristocrat greeting from Midlander female squashed a Midlander male): a raw swap plays exactly only
            // between IDENTICAL skeletons (Midlander/Highlander/Au Ra/Viera male share one; so do some others). Every
            // other borrow is refitted, same build or not; b42's build groups were too coarse.
            bool Same(int a, int b) => rigs.ContainsKey(a) && rigs.ContainsKey(b) && PapRetarget.RestDifference(rigs[a], rigs[b]) < PapRetarget.SameSkeleton;
            foreach (var key in _poses.EventKeys)
            {
                var have = Bodies.Where(b => Has(b, key)).ToHashSet();
                if (have.Count is 0 or 18) continue;
                foreach (var b in Bodies)
                {
                    if (have.Contains(b)) continue;
                    var donor = _donorOrder[b].Concat(Bodies).FirstOrDefault(d => have.Contains(d) && Same(d, b));
                    if (donor == 0) { refits.Add((b, key, have.ToList())); continue; }
                    swaps[PapPath(b, key)] = PapPath(donor, key);
                    donors[(b, key)] = donor;
                }
            }
            _framework.RunOnFrameworkThread(() =>
            {
                _swaps ??= swaps;   // b62: the refit hand-over may have run first (same instance either way)
                foreach (var kv in donors) _donorOf[kv.Key] = kv.Value;
                _log.Information($"UniversalPoses: {swaps.Count} borrowed animations across {_poses.EventKeys.Count} event poses (identical skeletons only; the rest are refitted).");
                Apply();
                _poses.Universal = _config.UniversalPoses;   // refresh the per-body lists now that donors are known
            });
            Refit(refits, rigs, sklHash, swaps);
        }
        catch (Exception e) { _log.Error(e, "UniversalPoses: building the swap list failed."); Status = "failed to build"; }
    }

    /// <summary>b59: a pose no body of this build ships is refitted from another build (PapRetarget) instead of left
    /// out: each refitted .pap is generated from the player's own game files into the plugin's config folder and handed
    /// to Penumbra as a file redirect in the same temporary mod. Deterministic, so every client running HDM generates
    /// identical files and peers see the same pose.
    ///
    /// The cache survives plugin updates and game patches (DM: no regeneration every hotfix). Each file is recorded in
    /// manifest.tsv with a hash of its inputs (donor pap + both skeletons). Same game version: trusted as is, no reads.
    /// New game version: every input is re-hashed and only the files whose inputs changed are regenerated. A new
    /// PapRetarget.Version regenerates everything; files no longer wanted are deleted.</summary>
    private void Refit(List<(int Body, string Key, IReadOnlyList<int> Have)> refits,
                       Dictionary<int, PapRetarget.Rig> rigs, Dictionary<int, string> sklHash, Dictionary<string, string> swaps)
    {
        var sw = Stopwatch.StartNew();
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        var donors = new Dictionary<(int, string), int>();
        int made = 0, failed = 0; long bytes = 0;
        var made1 = new Dictionary<string, (string Path, string Hash, bool Fresh)>(StringComparer.Ordinal);   // shared data files
        var keep = new List<string>();
        int links = 0, copies = 0;
        try
        {
            _refitDir = RefitRoot();
            Directory.CreateDirectory(_refitDir);
            var manifestFile = Path.Combine(_refitDir, "manifest.tsv");
            var game = GameVersion();
            var head = $"v{PapRetarget.Version}";
            var old = new Dictionary<string, string>(StringComparer.Ordinal);   // relative file -> input hash
            var sameGame = false;
            try
            {
                var lines = File.Exists(manifestFile) ? File.ReadAllLines(manifestFile) : [];
                if (lines.Length > 0 && lines[0].Split('\t') is [var v, var g] && v == head)
                {
                    sameGame = g == game;
                    foreach (var l in lines.Skip(1))
                        if (l.Split('\t') is [var f, var h]) old[f] = h;
                }
            }
            catch { old.Clear(); }
            var manifest = new List<string> { $"{head}\t{game}" };
            // b70 (the "shared binding" practice of cross-race animation mods): every adult body's skeleton
            // lists male Midlander (c0101) as a parent (male Viera has no parents but the same skeleton), and the game
            // plays a c0101-bound pap on any of them scaled to that body itself (vanilla does it for poses a body
            // doesn't ship; the cross-race sitting and idle mods ship one c0101-bound file per donor). So: a donor that
            // IS c0101 needs no file at all, the receiver's path points at c0101's own pap; any other donor is refitted
            // ONCE onto c0101 and that one file serves every receiver that picks it. Was one file per receiver (394 MB).
            const int Anchor = 101;
            // b71 (DM: stand memo lookup played nothing in b70 on male Midlander; the same bytes played in b69 from
            // refit/c0101/...). b70 pointed every receiver at refit/shared/cDONOR/...: one file for many paths, under a
            // path naming the donor, not the c0101 skeleton it is bound to. Not knowing which of the two broke it, b71
            // fixes both: each receiver gets its own path under c0101 (below), as a HARD LINK to the shared data (the
            // bytes stored once on disk; a copy if the volume refuses links).
            var bad = new HashSet<string>(StringComparer.Ordinal);
            Total = refits.Count;
            foreach (var (b, key, have) in refits)
            {
                if (_disposed) return;
                Done++;
                if (!rigs.ContainsKey(b) || !rigs.ContainsKey(Anchor)) continue;
                var donor = PapRetarget.ChooseDonor(b, have.Where(rigs.ContainsKey), x => rigs[x].HipHeight);
                if (donor == 0) continue;
                if (donor == Anchor)
                {
                    files[PapPath(b, key)] = PapPath(Anchor, key);   // a game path: the game scales c0101's own file
                    donors[(b, key)] = donor;
                    continue;
                }
                var rel = $"shared/c{donor:D4}/{key}.pap";
                if (bad.Contains(rel)) continue;
                var path = Path.Combine(_refitDir, rel.Replace('/', Path.DirectorySeparatorChar));
                try
                {
                if (!made1.ContainsKey(rel))
                {
                    string hash;
                    var exists = File.Exists(path);
                    if (sameGame && exists && old.TryGetValue(rel, out var known) && known.StartsWith($"{donor}:", StringComparison.Ordinal))
                        hash = known;   // fast path: nothing changed since the last load
                    else
                    {
                        var src = _data.GetFile(PapPath(donor, key))?.Data;
                        if (src == null) { bad.Add(rel); continue; }
                        hash = $"{donor}:{Hash(src)}{sklHash[donor]}{sklHash[Anchor]}";
                        if (!exists || !old.TryGetValue(rel, out var prev) || prev != hash)
                        {
                            if (!Generating) StartProgress();
                            var r = PapRetarget.Retarget(src, rigs[donor], rigs[Anchor], Anchor);
                            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                            var tmp = path + ".tmp";
                            File.WriteAllBytes(tmp, r.Pap);
                            File.Move(tmp, path, true);
                            made++;
                            made1[rel] = (path, hash, true);
                        }
                    }
                    manifest.Add($"{rel}\t{hash}");
                    bytes += new FileInfo(path).Length;
                    keep.Add(path);
                    if (!made1.ContainsKey(rel)) made1[rel] = (path, hash, false);
                }
                    // This receiver's own path to the shared data.
                    var (spath, shash, fresh) = made1[rel];
                    // b72: the path names the RECEIVER's race (refit/cBBBB/<key>.pap, exactly b69's layout). Every case seen fits
                    // "the race code in the file's path must be the body playing it" (the binding may be c0101): b70 put c0101's
                    // file under shared/c0201 and b71 put Roegadyn's under c0101/r0901, and neither played; b69, b71 on c0101,
                    // and redirects to another race's game file (b33) did.
                    var lrel = $"c{b:D4}/{key}.pap";
                    var lpath = Path.Combine(_refitDir, lrel.Replace('/', Path.DirectorySeparatorChar));
                    var lhash = $"{shash}>{rel}";
                    if (fresh || !File.Exists(lpath) || !old.TryGetValue(lrel, out var lold) || lold != lhash)
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(lpath)!);
                        if (File.Exists(lpath)) File.Delete(lpath);
                        bool linked;
                        try { linked = CreateHardLink(lpath, spath, nint.Zero); }   // Wine (Linux/Mac) maps this to link(2)
                        catch { linked = false; }                                    // no link support at all: copy
                        if (linked) links++;
                        else { File.Copy(spath, lpath, true); copies++; bytes += new FileInfo(lpath).Length; }
                    }
                    manifest.Add($"{lrel}\t{lhash}");
                    keep.Add(lpath);
                    files[PapPath(b, key)] = lpath;
                    donors[(b, key)] = donor;
                }
                catch (Exception e)
                {
                    bad.Add(rel);
                    if (failed++ < 5) _log.Warning($"UniversalPoses: refit of {key} c{donor:D4} -> c{Anchor:D4} failed: {e.Message}");
                }
            }
            // The manifest is only a cache index: failing to write it costs a slower next load, never this one.
            try
            {
                var mtmp = $"{manifestFile}.{Environment.ProcessId}.tmp";
                File.WriteAllLines(mtmp, manifest);
                File.Move(mtmp, manifestFile, true);
            }
            catch (Exception e) { _log.Warning($"UniversalPoses: could not save the cache index ({e.Message}); the next load re-checks the files."); }
            // Files from an older game or an old pose list: gone.
            var keepPaths = new HashSet<string>(keep, StringComparer.OrdinalIgnoreCase);
            foreach (var f in Directory.EnumerateFiles(_refitDir, "*.pap*", SearchOption.AllDirectories))
                if (!keepPaths.Contains(f)) { try { File.Delete(f); } catch { /* in use: next load */ } }
        }
        catch (Exception e) { _log.Error(e, "UniversalPoses: the refit pass failed; cross-build poses stay unavailable."); }
        finally
        {
            _log.Information($"UniversalPoses: refit pass done ({files.Count} files), handing them to Penumbra.");
            // b62: on a cached launch this pass finishes in moments and its hand-over could run BEFORE Build's swap
            // hand-over; it then saw no swap list and bailed silently, so no refit reached Penumbra (DM: a held fall
            // stopped holding). Both hand-overs now share the one swap dictionary and either order works.
            _framework.RunOnFrameworkThread(() =>
            {
                Refitting = false;
                try { FinishProgress(failed == 0 || files.Count > 0); }
                catch (Exception e) { _log.Warning($"UniversalPoses: progress notice: {e.Message}"); }
                Generating = false;
                if (_disposed) return;
                try
                {
                _swaps ??= swaps;
                foreach (var kv in files) _swaps[kv.Key] = kv.Value;
                foreach (var kv in donors) { _donorOf[kv.Key] = kv.Value; _refitted.Add(kv.Key); }
                var unique = made1.Count;
                RefitCache = (unique, bytes);
                _log.Information($"UniversalPoses: {files.Count} cross-build poses refitted, {unique} shared files ({made} generated now, " +
                                 $"{failed} failed, {bytes / 1048576.0:0.#} MB cache; {links} links and {copies} copies made now) in {sw.ElapsedMilliseconds} ms.");
                if (_registered) { try { _remove.Invoke(Tag, Priority); } catch { /* re-added below */ } _registered = false; }
                Apply();
                _poses.Universal = _config.UniversalPoses;
                }
                catch (Exception e) { _log.Error(e, "UniversalPoses: handing the refits to Penumbra failed."); }
            });
        }
    }

    /// <summary>b86: where the refitted files live. Sync plugins upload every modded
    /// file a character uses, and only know files under Penumbra's mod folder or their own cache: one threw on a
    /// refit in HDM's config folder and dropped the whole character, so nothing synced (DM, 23 Dec). The cache is now
    /// a mod folder of its own in Penumbra's mod directory. It carries a meta.json, because Penumbra flags any folder
    /// without one as a broken mod, and no option lists the files, so turning the mod on changes nothing: HDM still
    /// applies them through its temporary mod. Bonus: peers without HDM now receive the borrowed pose through sync.
    /// Without a usable Penumbra mod folder, the old config-folder cache stays (nothing to sync there anyway).</summary>
    private string RefitRoot()
    {
        string? modDir = null;
        try { modDir = _modDir.Invoke(); } catch { /* Penumbra not up */ }
        if (string.IsNullOrEmpty(modDir) || !Directory.Exists(modDir))
        {
            _log.Information("UniversalPoses: no Penumbra mod folder; borrowed poses are cached in HDM's config folder.");
            return _oldRefitDir;
        }
        var root = Path.Combine(modDir, RefitFolder);
        try
        {
            // Same drive: move the old cache over (hard links survive a move). Otherwise it is regenerated once.
            if (Directory.Exists(_oldRefitDir) && !Directory.Exists(root))
                try { Directory.Move(_oldRefitDir, root); _log.Information($"UniversalPoses: moved the refit cache to {root}."); }
                catch (IOException) { /* another drive */ }
            Directory.CreateDirectory(root);
            var meta = Path.Combine(root, "meta.json");
            var json = System.Text.Json.JsonSerializer.Serialize(new
            {
                FileVersion = 3,
                Name = RefitFolder,
                Author = "HDM",
                Description = "Poses HDM borrows between races, refitted to each body from your own game files. " +
                              "HDM applies them itself: this mod does nothing when enabled, and you can leave it off. " +
                              "Deleting it is safe; HDM rebuilds it on its next load.",
                Version = "",
                Website = "",
                ModTags = new[] { "HDM" },
            }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            if (!File.Exists(meta) || File.ReadAllText(meta) != json) File.WriteAllText(meta, json);
            if (Directory.Exists(_oldRefitDir))
                try { Directory.Delete(_oldRefitDir, true); } catch { /* in use: next load */ }
            return root;
        }
        catch (Exception e)
        {
            _log.Warning($"UniversalPoses: could not use {root} ({e.Message}); borrowed poses are cached in HDM's config folder.");
            return _oldRefitDir;
        }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string lpFileName, string lpExistingFileName, nint lpSecurityAttributes);

    private static string Hash(byte[] d) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(d), 0, 8);

    // ---- first-generation progress: a Dalamud toast with a bar (shown even with the window closed), and the window's
    // loading panel (MainWindow reads Generating / Done / Total) ----

    /// <summary>b59: true while refits are being generated (first run, or a patch changed their inputs).</summary>
    public bool Generating { get; private set; }
    /// <summary>Progress of the refit pass, for the loading panel.</summary>
    public int Done { get; private set; }
    public int Total { get; private set; }

    private IActiveNotification? _toast;
    private System.Threading.Timer? _toastTick;

    private void StartProgress()
    {
        Generating = true;
        _framework.RunOnFrameworkThread(() =>
        {
            if (_notifications == null || _disposed) return;
            _toast = _notifications.AddNotification(new Notification
            {
                Title = "HDM: fitting poses to every race",
                Content = "First run after an install or a game patch. This happens once.",
                Type = NotificationType.Info,
                HardExpiry = DateTime.MaxValue,
                InitialDuration = TimeSpan.MaxValue,
                ShowIndeterminateIfNoExpiry = false,
                UserDismissable = true,
                Progress = 0,
            });
            _toastTick = new System.Threading.Timer(_ => _framework.RunOnFrameworkThread(() =>
            {
                if (_toast != null && Total > 0) _toast.Progress = (float)Done / Total;
            }), null, 250, 250);
        });
    }

    private void FinishProgress(bool ok)
    {
        _toastTick?.Dispose(); _toastTick = null;
        if (_toast == null) return;
        _toast.Progress = 1;
        _toast.Type = ok ? NotificationType.Success : NotificationType.Warning;
        _toast.Content = ok ? "Every pose now plays on every race." : "Some poses could not be fitted; see the log.";
        _toast.HardExpiry = DateTime.Now.AddSeconds(5);
        _toast = null;
    }

    /// <summary>The installed game version (ffxivgame.ver plus each expansion's .ver): same version = trust the cache.</summary>
    private static string GameVersion()
    {
        try
        {
            var dir = Path.GetDirectoryName(Environment.ProcessPath)!;
            var parts = new List<string> { File.ReadAllText(Path.Combine(dir, "ffxivgame.ver")).Trim() };
            var sq = Path.Combine(dir, "sqpack");
            if (Directory.Exists(sq))
                foreach (var ex in Directory.GetDirectories(sq, "ex*").OrderBy(x => x, StringComparer.Ordinal))
                {
                    var ver = Path.Combine(ex, Path.GetFileName(ex) + ".ver");
                    if (File.Exists(ver)) parts.Add(File.ReadAllText(ver).Trim());
                }
            return string.Join("+", parts);
        }
        catch { return "unknown"; }
    }

    /// <summary>b59: true when this body's copy of <paramref name="key"/> is refitted from another build.</summary>
    public bool IsRefit(int body, string key) => _refitted.Contains((body, key));

    private void Apply()
    {
        if (_swaps == null) return;
        try
        {
            if (_config.UniversalPoses && !_registered)
            {
                var ec = _add.Invoke(Tag, _swaps, string.Empty, Priority);
                _registered = ec.ToString() == "Success";
                Status = _registered ? "" : $"Penumbra said {ec}";
                _log.Information($"UniversalPoses: registered {_swaps.Count} swaps with Penumbra -> {ec}");
            }
            else if (!_config.UniversalPoses && _registered)
            {
                _remove.Invoke(Tag, Priority);
                _registered = false;
            }
            if (!_config.UniversalPoses) Status = "off";
        }
        catch (Exception e)
        {
            _registered = false;
            Status = "Penumbra not available";
            _log.Warning($"UniversalPoses: Penumbra unavailable ({e.GetType().Name}); poses stay on their own bodies.");
        }
    }

    private static string PapPath(int body, string key) => $"chara/human/c{body:D4}/animation/a0001/bt_common/{key}.pap";
    private bool Has(int body, string key) => _data.FileExists(PapPath(body, key));

    /// <summary>The body this body borrows <paramref name="key"/> from (0 = it has its own, or nobody has it).</summary>
    public int DonorFor(int body, string key) => _donorOf.GetValueOrDefault((body, key));

    // b42 (DM): paps carry bone TRANSLATIONS, not just rotations, so a donor of another build squashes or stretches the
    // body (a Lalafell pose crushed a Midlander; Elezen and Hrothgar poses stretched smaller bodies). Borrow only within
    // a build group. b59: a pose no compatible body ships is refitted from another build instead (Refit, PapRetarget).
    //   0 Lalafell · 1 Elezen · 2 Roegadyn + Hrothgar · 3 everyone else (Midlander, Highlander, Miqo'te, Au Ra, Viera)
    public static int BuildGroup(int body) => (body / 100) switch { 11 or 12 => 0, 5 or 6 => 1, 9 or 10 or 15 or 16 => 2, _ => 3 };

    // Donor preference within the group: the body's own skeleton fallback chain, then the same sex, then Midlander.
    private int[] BuildOrder(int body)
    {
        var group = BuildGroup(body);
        var chain = _poses.BodyChain(body).Where(b => b != body && BuildGroup(b) == group).ToList();
        bool Male(int b) => b / 100 % 2 == 1;
        var rest = Bodies.Where(b => b != body && !chain.Contains(b) && BuildGroup(b) == group)
            .OrderBy(b => Male(b) == Male(body) ? 0 : 1)
            .ThenBy(b => b == 101 || b == 201 ? 0 : 1);
        return chain.Where(Bodies.Contains).Concat(rest).ToArray();
    }

    /// <summary>"Midlander ♂" for 101, "Au Ra ♀" for 1401.</summary>
    public static string BodyName(int body)
    {
        string[] races = ["Midlander", "Highlander", "Elezen", "Miqo'te", "Roegadyn", "Lalafell", "Au Ra", "Hrothgar", "Viera"];
        var h = body / 100;
        var r = (h - 1) / 2;
        return r is >= 0 and < 9 ? $"{races[r]} {(h % 2 == 1 ? "♂" : "♀")}" : $"c{body:D4}";
    }

    /// <summary>The adult bodies that ship their own animation for <paramref name="key"/>.</summary>
    public IReadOnlyList<int> NativeBodies(string key) => Bodies.Where(b => Has(b, key)).ToList();

    public void Dispose()
    {
        _disposed = true;
        _toastTick?.Dispose();
        _toast?.DismissNow();
        _penumbraReady.Dispose();
        try { if (_registered) _remove.Invoke(Tag, Priority); } catch { /* Penumbra gone first */ }
    }
}
