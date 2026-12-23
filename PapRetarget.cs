using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace HDM;

/// <summary>
/// b59: refit one body's animation (.pap) to another body's skeleton, so a pose only some races ship plays on every race
/// without squashing or stretching (the reason b42 limited UniversalPoses to same-build donors).
///
/// The method (credit: the Enceladeum Cross-Race Sitting mod):
///  1. Match joints by name AND parent; leave physique joints (breasts, tail, ears, hair, face, jaw) to the receiver.
///  2. Keep the donor's rotation curves and timing untouched: how far a knee bends, and when.
///  3. Rebuild every joint's translation from the receiver: receiver_rest + factor * (donor - donor_rest), factor = the
///     per-axis rest ratio (only where both rests share a sign and are not ~0; clamped 0.25..4). A spline translation is a
///     linear map of its quantised range, so this rewrites only the min/max (or static) floats: exact, no re-encoding.
///  4. The root (n_hara) scales by the hip-height ratio, then lifts or lowers so the lowest contact joint sits where the
///     donor's did (scaled): feet stay on the floor, a lying body stays on the ground.
///  5. The file is rebound to the receiver's skeleton (binding name, track indices, PAP header body).
/// Everything is read from the player's own game files at runtime; nothing derived from game data ships with HDM.
/// </summary>
public static partial class PapRetarget
{
    /// <summary>Bump when the output for the same inputs changes (it is part of the cache key).</summary>
    public const int Version = 2;   // 2 (b69): attachment points at scale 1; n_hhiji scale held at 1 on bodies that never scale it

    private static readonly string[] Physique =
        ["j_mune", "j_sippo", "n_sippo", "j_mimi", "n_ear", "j_ear", "j_kami", "n_kami", "j_f_", "n_buki_tate", "j_ago"];
    private static readonly string[] Contacts =
        ["j_kosi", "j_asi_b_l", "j_asi_b_r", "j_asi_c_l", "j_asi_c_r", "j_asi_d_l", "j_asi_d_r", "j_asi_e_l", "j_asi_e_r",
         "j_ude_b_l", "j_ude_b_r", "j_te_l", "j_te_r"];
    private const double MaxFloorShift = 0.25;

    // b69, from cross-race animation-mod practice (verified in game, 2026-12-09):
    //  - Attachment points (where a held prop, a sheathed weapon or an armour piece hangs) have rest offsets that are tiny
    //    on some axes, so the per-axis ratio hits its clamp and moves them far from the hand or hip (a sheath point 25 cm
    //    off where the donor moves it 7.9). Map them at scale 1: receiver rest + the donor's own movement.
    //  - The elbow helper n_hhiji: most bodies' own clips scale it (~1.5 to 1.75), but c0901, c1101, c1201 and c1501 never
    //    do, and gear weighted to it balloons on those bodies when a refit carries the donor's ~1.7. Held at 1 there.
    private static readonly string[] Attachments =
        ["j_buki_", "j_buki2_", "n_buki_l", "n_buki_r", "n_hijisoubi", "n_hizasoubi", "n_kataarmor", "n_throw"];
    private static readonly string[] HeldScaleBones = ["n_hhiji_l", "n_hhiji_r"];
    private static readonly int[] NoHelperScaleBodies = [901, 1101, 1201, 1501];
    private static HashSet<string>? HeldScale(int receiverBody)
        => Array.IndexOf(NoHelperScaleBodies, receiverBody) >= 0 ? new HashSet<string>(HeldScaleBones, StringComparer.Ordinal) : null;

    /// <summary>A human skeleton (.sklb): bone names, parents and reference pose (hkQsTransform: t xyz_, r xyzw, s xyz_).</summary>
    public sealed class Rig
    {
        public readonly string[] Names;
        public readonly int[] Parents;
        public readonly double[][] Ref;
        public readonly Dictionary<string, int> Index;
        public Rig(string[] names, int[] parents, double[][] r)
        {
            Names = names; Parents = parents; Ref = r;
            Index = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < names.Length; i++) Index.TryAdd(names[i], i);
        }
        public double HipHeight => Ref[Index["n_hara"]][1];

        public static Rig Load(byte[] sklb)
        {
            var tag = HkTag.Read(sklb);
            var container = tag.Container("hkaAnimationContainer");
            var skel = (HkTag.Obj)((IList)container["skeletons"]!)[0]!;
            var bones = (IList)skel["bones"]!;
            var names = new string[bones.Count];
            for (var i = 0; i < names.Length; i++) names[i] = (string)((HkTag.Obj)bones[i]!)["name"]!;
            var parents = ((long[])skel["parentIndices"]!).Select(p => (int)p).ToArray();
            var refPose = ((float[][])skel["referencePose"]!).Select(v => v.Select(f => (double)f).ToArray()).ToArray();
            return new Rig(names, parents, refPose);
        }
    }

    public sealed record Result(byte[] Pap, double FloorShift, int Animations, int KeptTracks, int DroppedTracks);

    /// <summary>Refit <paramref name="donorPap"/> (authored on <paramref name="donor"/>) to <paramref name="receiver"/>,
    /// as the file body <paramref name="receiverBody"/> loads. Throws on anything it does not understand; the caller
    /// then leaves that pose alone.</summary>
    public static Result Retarget(byte[] donorPap, Rig donor, Rig receiver, int receiverBody)
    {
        if (donorPap.Length < 26 || donorPap[0] != 'p' || donorPap[1] != 'a' || donorPap[2] != 'p' || donorPap[3] != ' ')
            throw new InvalidDataException("not a pap");
        var hkOff = BitConverter.ToInt32(donorPap, 18);
        var tmbOff = BitConverter.ToInt32(donorPap, 22);
        if (hkOff <= 26 || tmbOff <= hkOff || tmbOff > donorPap.Length) throw new InvalidDataException("pap offsets");

        var tag = HkTag.Read(donorPap[hkOff..tmbOff]);
        var container = tag.Container("hkaAnimationContainer");
        var anims = (IList)container["animations"]!;
        var binds = (IList)container["bindings"]!;
        if (anims.Count == 0 || anims.Count != binds.Count) throw new InvalidDataException("animations/bindings");

        var map = TranslationMap(donor, receiver);
        var held = HeldScale(receiverBody);
        var donorClips = new List<Clip>();
        double shift = 0;
        int kept = 0, dropped = 0;
        for (var ai = 0; ai < anims.Count; ai++)
        {
            var a = (HkTag.Obj)anims[ai]!;
            var b = (HkTag.Obj)binds[ai]!;
            if (!ReferenceEquals(b["animation"], a)) throw new InvalidDataException("binding order");
            var clip = Clip.Of(a, b, donor);
            donorClips.Add(clip);
            if (ai == 0)
            {
                // Floor fit from the first animation's first frame (the sitting mod's ground fit, applied to every pose).
                var hip = map["n_hara"];
                try
                {
                    var src = Lowest(clip, 0, donor, null);
                    var dst = Lowest(clip, 0, receiver, map);
                    var s = src * hip.Scale[1] - dst;
                    if (Math.Abs(s) < MaxFloorShift) shift = s;
                }
                catch (NotSupportedException) { /* a quaternion encoding we can't sample: no fit, the hip ratio alone */ }
                map["n_hara"] = (hip.Scale, [0, shift, 0]);
            }
            var (k, d) = Rebind(a, b, clip, receiver, map, receiverBody, held);
            kept += k; dropped += d;
        }

        var hk = tag.Write();
        // Check our own output before anyone loads it (the sitting mod's check): it parses back, every block walks to its end,
        // and the receiver's pose sampled from it matches the donor's mapped pose at three frames.
        var back = HkTag.Read(hk).Container("hkaAnimationContainer");
        var backAnims = (IList)back["animations"]!;
        var backBinds = (IList)back["bindings"]!;
        if (backAnims.Count != anims.Count) throw new InvalidDataException("round trip");
        for (var ai = 0; ai < backAnims.Count; ai++)
        {
            var a = (HkTag.Obj)backAnims[ai]!;
            var c = Clip.Of(a, (HkTag.Obj)backBinds[ai]!, receiver);
            if (c.Blocks.Count != donorClips[ai].Blocks.Count) throw new InvalidDataException("round trip blocks");
            var last = (long)a["numFrames"]! - 1;
            try
            {
                foreach (var f in new[] { 0.0, last * 0.413, last })
                {
                    var got = Pose(c, f, receiver, null);
                    var want = Pose(donorClips[ai], f, receiver, map, held);
                    for (var i = 0; i < got.Length; i++)
                        for (var j = 0; j < 11; j++)
                            if (Math.Abs(got[i][j] - want[i][j]) > 1.3e-6)
                                throw new InvalidDataException($"round trip pose: {receiver.Names[i]}[{j}] at frame {f:0.##}");
                }
            }
            catch (NotSupportedException) { /* a quaternion encoding we can't sample: the structural walk above stands */ }
        }

        // PAP: header (receiver body, new timeline offset) + animation table + havok + pad16 + the donor's timelines.
        var header = donorPap[..26];
        BitConverter.GetBytes((ushort)receiverBody).CopyTo(header, 10);
        var newTmb = (hkOff + hk.Length + 15) & ~15;
        BitConverter.GetBytes(newTmb).CopyTo(header, 22);
        using var ms = new MemoryStream(newTmb + donorPap.Length - tmbOff);
        ms.Write(header);
        ms.Write(donorPap, 26, hkOff - 26);
        ms.Write(hk);
        ms.Write(new byte[newTmb - hkOff - hk.Length]);
        ms.Write(donorPap, tmbOff, donorPap.Length - tmbOff);
        return new Result(ms.ToArray(), shift, anims.Count, kept, dropped);
    }

    /// <summary>The donor to refit from when no body of the receiver's build ships the pose: the same sex first (event
    /// poses are often styled per sex), then the closest hip height (the smallest rescale).</summary>
    public static int ChooseDonor(int body, IEnumerable<int> candidates, Func<int, double> hipHeight)
    {
        static bool Male(int b) => b / 100 % 2 == 1;
        var own = hipHeight(body);
        return candidates.OrderBy(b => Male(b) == Male(body) ? 0 : 1)
                         .ThenBy(b => Math.Abs(Math.Log(hipHeight(b) / own)))
                         .ThenBy(b => b)
                         .FirstOrDefault();
    }

    /// <summary>b60: the largest rest translation difference (metres) between two skeletons over the joints a refit maps
    /// (physique excluded). Near zero = the same skeleton: a raw file swap plays exactly, no refit needed.</summary>
    public static double RestDifference(Rig a, Rig b)
    {
        double m = 0;
        foreach (var (name, i) in a.Index)
        {
            if (!b.Index.TryGetValue(name, out var j) || Physique.Any(p => name.StartsWith(p, StringComparison.Ordinal))) continue;
            for (var k = 0; k < 3; k++) m = Math.Max(m, Math.Abs(a.Ref[i][k] - b.Ref[j][k]));
        }
        return m;
    }

    /// <summary>Below this the skeletons count as the same (a swap plays exactly).</summary>
    public const double SameSkeleton = 0.001;

    // ---- the joint map ----------------------------------------------------------------------------------------

    private static string? ParentName(Rig r, int i) => r.Parents[i] < 0 ? null : r.Names[r.Parents[i]];

    /// <summary>bone -> (scale, offset) per axis: receiver_rest + scale * (donor - donor_rest) == donor * scale + offset.</summary>
    public static Dictionary<string, (double[] Scale, double[] Offset)> TranslationMap(Rig donor, Rig receiver)
    {
        var map = new Dictionary<string, (double[], double[])>(StringComparer.Ordinal);
        foreach (var (name, si) in donor.Index)
        {
            if (!receiver.Index.TryGetValue(name, out var ti)) continue;
            if (Physique.Any(p => name.StartsWith(p, StringComparison.Ordinal))) continue;
            if (ParentName(donor, si) != ParentName(receiver, ti)) continue;
            var a = donor.Ref[si];
            var b = receiver.Ref[ti];
            var scale = new double[] { 1, 1, 1 };
            var offset = new double[3];
            for (var j = 0; j < 3; j++)
            {
                if (Math.Abs(a[j]) > 0.01 && a[j] * b[j] > 0 && !Attachments.Any(x => name.StartsWith(x, StringComparison.Ordinal)))
                    scale[j] = Math.Clamp(b[j] / a[j], 0.25, 4.0);
                offset[j] = b[j] - a[j] * scale[j];
            }
            map[name] = (scale, offset);
        }
        if (!map.ContainsKey("n_hara")) throw new InvalidDataException("no n_hara");
        var ratio = receiver.HipHeight / donor.HipHeight;
        map["n_hara"] = (new[] { ratio, ratio, ratio }, new double[3]);
        return map;
    }

    // ---- spline-compressed animation layout and sampling ------------------------------------------------------

    private sealed class Vec
    {
        public readonly bool[] Spl = new bool[3];
        public readonly double?[] Static = new double?[3];
        public readonly (double Min, double Max)?[] Range = new (double, double)?[3];
        public readonly int[] FloatAt = new int[3];   // absolute offset of this axis' range/static float(s), -1 = none
        public int N = -1, Deg;
        public double[] Knots = [];
        public double[][] Cp = [];
    }

    private sealed class Rot
    {
        public int N = -1, Deg, Q;
        public double[] Knots = [];
        public double[][] Cp = [];
        public double[]? Static;
        public bool Has;
    }

    private sealed class Track
    {
        public Vec Pos = null!, Scl = null!;
        public Rot Rot = null!;
        public int Start, End;
    }

    private static readonly int[] QSize = [4, 5, 6, 3, 2, 16];
    private static readonly int[] QAlign = [4, 1, 2, 1, 2, 4];

    private static int Align(int o, int a, int b) => b + (o - b + a - 1) / a * a;

    private static Vec ReadVec(byte[] d, ref int o, int flags, int q, int b)
    {
        var v = new Vec();
        var any = false;
        for (var i = 0; i < 3; i++) { v.Spl[i] = (flags >> (4 + i) & 1) != 0; any |= v.Spl[i]; }
        if (any)
        {
            v.N = BitConverter.ToUInt16(d, o); v.Deg = d[o + 2]; o += 3;
            v.Knots = d.AsSpan(o, v.N + v.Deg + 2).ToArray().Select(x => (double)x).ToArray();
            o += v.N + v.Deg + 2;
            o = Align(o, 4, b);
        }
        for (var i = 0; i < 3; i++)
        {
            v.FloatAt[i] = -1;
            if (v.Spl[i]) { v.FloatAt[i] = o; v.Range[i] = (BitConverter.ToSingle(d, o), BitConverter.ToSingle(d, o + 4)); o += 8; }
            else if ((flags >> i & 1) != 0) { v.FloatAt[i] = o; v.Static[i] = BitConverter.ToSingle(d, o); o += 4; }
        }
        if (any)
        {
            var w = q == 0 ? 1 : 2;
            var m = v.Spl.Count(x => x);
            v.Cp = new double[v.N + 1][];
            for (var k = 0; k <= v.N; k++)
            {
                v.Cp[k] = new double[3];
                var c = 0;
                for (var i = 0; i < 3; i++)
                {
                    if (!v.Spl[i]) continue;
                    var at = o + (k * m + c) * w;
                    var t = w == 1 ? d[at] / 255.0 : BitConverter.ToUInt16(d, at) / 65535.0;
                    var (lo, hi) = v.Range[i]!.Value;
                    v.Cp[k][i] = lo + t * (hi - lo);
                    c++;
                }
            }
            o += (v.N + 1) * m * w;
        }
        o = Align(o, 4, b);
        return v;
    }

    private static Rot ReadRot(byte[] d, ref int o, int flags, int q, int b)
    {
        if (q > 5) throw new InvalidDataException($"rotation quantisation {q}");
        var r = new Rot { Q = q };
        int s = QSize[q], a = QAlign[q];
        if ((flags & 0xf0) != 0)
        {
            r.N = BitConverter.ToUInt16(d, o); r.Deg = d[o + 2]; o += 3;
            r.Knots = d.AsSpan(o, r.N + r.Deg + 2).ToArray().Select(x => (double)x).ToArray();
            o += r.N + r.Deg + 2;
            o = Align(o, a, b);
            var at = o;
            r.Has = true;
            o += (r.N + 1) * s;
            r.Cp = Enumerable.Range(0, r.N + 1).Select(k => d[(at + k * s)..(at + (k + 1) * s)]).Select(x => Quat(x, q)).ToArray()!;
        }
        else if ((flags & 0x0f) != 0)
        {
            o = Align(o, a, b);
            r.Static = Quat(d[o..(o + s)], q);
            r.Has = true;
            o += s;
        }
        o = Align(o, 4, b);
        return r;
    }

    /// <summary>Decoded quaternion (x y z w); null for an encoding we can lay out but not decode (sampling then refuses).</summary>
    private static double[]? Quat(byte[] q, int type)
    {
        const double S = 0.7071067811865476;
        long a, bb, c; int shift; bool neg; double f, h;
        switch (type)
        {
            case 1:
            {
                long v = 0;
                for (var i = 4; i >= 0; i--) v = v << 8 | q[i];
                const long M = 0xfff;
                f = S / (M >> 1); h = M >> 1;
                a = v & M; bb = v >> 12 & M; c = v >> 24 & M; shift = (int)(v >> 36 & 3); neg = (v >> 38 & 1) != 0;
                break;
            }
            case 2:
            {
                int x = BitConverter.ToUInt16(q, 0), y = BitConverter.ToUInt16(q, 2), z = BitConverter.ToUInt16(q, 4);
                const int M = 0x7fff;
                a = x & M; bb = y & M; c = z & M; shift = (y >> 14 & 2) | x >> 15; neg = z >> 15 != 0;
                f = S / (M / 2.0); h = M / 2.0;
                break;
            }
            case 0:
            {
                var v = BitConverter.ToUInt32(q, 0);
                var R = (v >> 18 & 0x3ff) / 1023.0; R = 1.0 - R * R;
                double pt = v & 0x3ffff;
                var phi = Math.Floor(Math.Sqrt(pt)); var theta = 0.0;
                if (phi > 0) { theta = Math.PI / 4 * (pt - phi * phi) / phi; phi = Math.PI / 2 / 511.0 * phi; }
                var mag = Math.Sqrt(Math.Max(0.0, 1.0 - R * R));
                var r = new[] { Math.Sin(phi) * Math.Cos(theta) * mag, Math.Sin(phi) * Math.Sin(theta) * mag, Math.Cos(phi) * mag, R };
                uint[] bits = [0x10000000, 0x20000000, 0x40000000, 0x80000000];
                for (var i = 0; i < 4; i++) if ((v & bits[i]) != 0) r[i] = -r[i];
                return r;
            }
            case 5:
                return [BitConverter.ToSingle(q, 0), BitConverter.ToSingle(q, 4), BitConverter.ToSingle(q, 8), BitConverter.ToSingle(q, 12)];
            default:
                return null;
        }
        var vals = new List<double> { (a - h) * f, (bb - h) * f, (c - h) * f };
        var w = Math.Sqrt(Math.Max(0, 1 - vals.Sum(x => x * x)));
        if (neg) w = -w;
        vals.Insert(shift, w);
        return vals.ToArray();
    }

    private static Track[] ParseBlock(HkTag.Obj a, int block, out int end)
    {
        var d = (byte[])a["data"]!;
        var b = (int)((long[])a["blockOffsets"]!)[block];
        var n = (int)(long)a["numberOfTransformTracks"]!;
        var o = b + (int)(long)a["maskAndQuantizationSize"]!;
        var tracks = new Track[n];
        for (var t = 0; t < n; t++)
        {
            int qb = d[b + t * 4], pf = d[b + t * 4 + 1], rf = d[b + t * 4 + 2], sf = d[b + t * 4 + 3];
            var s0 = o;
            var pos = ReadVec(d, ref o, pf, qb & 3, b);
            var rot = ReadRot(d, ref o, rf, qb >> 2 & 15, b);
            var scl = ReadVec(d, ref o, sf, qb >> 6 & 3, b);
            tracks[t] = new Track { Pos = pos, Rot = rot, Scl = scl, Start = s0, End = o };
        }
        end = o;
        return tracks;
    }

    private static double[] BSpline(double[][] cp, double[] knots, int deg, double u)
    {
        var n = cp.Length - 1;
        var k = 0;
        while (k < knots.Length && knots[k] <= u) k++;
        k = Math.Min(Math.Max(k - 1, deg), n);
        var dd = new double[deg + 1][];
        for (var j = 0; j <= deg; j++) dd[j] = (double[])cp[k - deg + j].Clone();
        for (var r = 1; r <= deg; r++)
            for (var j = deg; j >= r; j--)
            {
                var i = j + k - deg;
                var den = knots[i + deg - r + 1] - knots[i];
                var al = den == 0 ? 0 : (u - knots[i]) / den;
                for (var x = 0; x < dd[j].Length; x++) dd[j][x] = (1 - al) * dd[j - 1][x] + al * dd[j][x];
            }
        return dd[deg];
    }

    private static double?[] SampleVec(Vec v, double frame)
    {
        var o = new double?[3];
        for (var i = 0; i < 3; i++) if (v.Static[i] is { } s) o[i] = s;
        if (v.N >= 0)
        {
            var c = BSpline(v.Cp, v.Knots, v.Deg, frame);
            for (var i = 0; i < 3; i++) if (v.Spl[i]) o[i] = c[i];
        }
        return o;
    }

    private static double[]? SampleRot(Rot r, double frame)
    {
        if (!r.Has) return null;
        if (r.N >= 0)
        {
            if (r.Cp.Any(x => x == null)) throw new NotSupportedException("quaternion encoding");
            var q = BSpline(r.Cp, r.Knots, r.Deg, frame);
            var len = Math.Sqrt(q.Sum(x => x * x));
            return q.Select(x => x / len).ToArray();
        }
        return r.Static ?? throw new NotSupportedException("quaternion encoding");
    }

    /// <summary>One animation with its binding, read against the skeleton it is bound to.</summary>
    private sealed class Clip
    {
        public HkTag.Obj Anim = null!;
        public string[] Bones = [];
        public List<(int Base, Track[] Tracks)> Blocks = new();

        public static Clip Of(HkTag.Obj a, HkTag.Obj b, Rig rig)
        {
            if (a.ClassName != "hkaSplineCompressedAnimation") throw new InvalidDataException(a.ClassName);
            if (a["numberOfFloatTracks"] is long nf && nf != 0) throw new InvalidDataException("float tracks");
            var n = (int)(long)a["numberOfTransformTracks"]!;
            if ((int)(long)a["maskAndQuantizationSize"]! != 4 * n) throw new InvalidDataException("mask size");
            var idx = (long[])b["transformTrackToBoneIndices"]!;
            if (idx.Length != n) throw new InvalidDataException("binding length");
            var c = new Clip { Anim = a, Bones = idx.Select(i => rig.Names[i]).ToArray() };
            if (c.Bones.Distinct().Count() != n) throw new InvalidDataException("duplicate bones");
            var offs = (long[])a["blockOffsets"]!;
            var floats = a["floatBlockOffsets"] as long[] ?? [];
            for (var i = 0; i < offs.Length; i++)
            {
                var tracks = ParseBlock(a, i, out var end);
                if (i < floats.Length && end - offs[i] != floats[i]) throw new InvalidDataException("block walk");
                c.Blocks.Add(((int)offs[i], tracks));
            }
            return c;
        }
    }

    /// <summary>Local pose of <paramref name="rig"/> at <paramref name="frame"/>, the clip's tracks (mapped when given)
    /// over the rig's reference pose.</summary>
    private static double[][] Pose(Clip clip, double frame, Rig rig, Dictionary<string, (double[] Scale, double[] Offset)>? map,
        HashSet<string>? held = null)
    {
        var width = (int)(long)clip.Anim["maxFramesPerBlock"]! - 1;
        var block = Math.Min((int)(frame / width), clip.Blocks.Count - 1);
        var pose = rig.Ref.Select(r => (double[])r.Clone()).ToArray();
        var tracks = clip.Blocks[block].Tracks;
        for (var t = 0; t < tracks.Length; t++)
        {
            var bone = clip.Bones[t];
            if (!rig.Index.TryGetValue(bone, out var i) || (map != null && !map.ContainsKey(bone))) continue;
            var local = frame - width * block;
            var p = SampleVec(tracks[t].Pos, local);
            if (map != null)
            {
                var (s, off) = map[bone];
                for (var j = 0; j < 3; j++) if (p[j] is { } x) p[j] = x * s[j] + off[j];
            }
            for (var j = 0; j < 3; j++) if (p[j] is { } x) pose[i][j] = x;
            if (SampleRot(tracks[t].Rot, local) is { } q) for (var j = 0; j < 4; j++) pose[i][4 + j] = q[j];
            var sc = SampleVec(tracks[t].Scl, local);
            for (var j = 0; j < 3; j++) if (sc[j] is { } x) pose[i][8 + j] = held != null && held.Contains(bone) ? 1.0 : x;
        }
        return pose;
    }

    private static double[] Cross(double[] a, double[] b) =>
        [a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0]];

    private static double[] QRotate(double[] q, double[] v)
    {
        double[] u = [q[0], q[1], q[2]];
        var c = Cross(u, v);
        var cc = Cross(u, c);
        return [v[0] + 2 * (q[3] * c[0] + cc[0]), v[1] + 2 * (q[3] * c[1] + cc[1]), v[2] + 2 * (q[3] * c[2] + cc[2])];
    }

    private static double[] QMul(double[] a, double[] b)
    {
        double[] av = [a[0], a[1], a[2]], bv = [b[0], b[1], b[2]];
        var c = Cross(av, bv);
        return [a[3] * bv[0] + b[3] * av[0] + c[0], a[3] * bv[1] + b[3] * av[1] + c[1], a[3] * bv[2] + b[3] * av[2] + c[2],
                a[3] * b[3] - (av[0] * bv[0] + av[1] * bv[1] + av[2] * bv[2])];
    }

    /// <summary>Model-space joint positions (forward kinematics over the rig's parents).</summary>
    private static double[][] ModelPositions(double[][] local, int[] parents)
    {
        var n = parents.Length;
        var pos = new double[n][]; var rot = new double[n][]; var scl = new double[n][];
        for (var i = 0; i < n; i++)
        {
            pos[i] = [local[i][0], local[i][1], local[i][2]];
            var r = new[] { local[i][4], local[i][5], local[i][6], local[i][7] };
            var len = Math.Sqrt(r.Sum(x => x * x));
            rot[i] = r.Select(x => x / len).ToArray();
            scl[i] = [local[i][8], local[i][9], local[i][10]];
            var p = parents[i];
            if (p < 0) continue;
            var sp = new[] { scl[p][0] * pos[i][0], scl[p][1] * pos[i][1], scl[p][2] * pos[i][2] };
            var rp = QRotate(rot[p], sp);
            pos[i] = [pos[p][0] + rp[0], pos[p][1] + rp[1], pos[p][2] + rp[2]];
            rot[i] = QMul(rot[p], rot[i]);
            scl[i] = [scl[i][0] * scl[p][0], scl[i][1] * scl[p][1], scl[i][2] * scl[p][2]];
        }
        if (pos.Any(v => v.Any(x => !double.IsFinite(x)))) throw new InvalidDataException("pose not finite");
        return pos;
    }

    private static double Lowest(Clip clip, double frame, Rig rig, Dictionary<string, (double[] Scale, double[] Offset)>? map)
    {
        var p = ModelPositions(Pose(clip, frame, rig, map), rig.Parents);
        return Contacts.Where(rig.Index.ContainsKey).Min(n => p[rig.Index[n]][1]);
    }

    // ---- rebinding ------------------------------------------------------------------------------------------

    private static void PatchTranslation(byte[] buf, Track t, double[] scale, double[] offset)
    {
        for (var axis = 0; axis < 3; axis++)
        {
            var at = t.Pos.FloatAt[axis];
            if (at < 0) continue;
            var count = t.Pos.Spl[axis] ? 2 : 1;
            for (var k = 0; k < count; k++, at += 4)
            {
                var v = (double)BitConverter.ToSingle(buf, at);
                BitConverter.GetBytes((float)(v * scale[axis] + offset[axis])).CopyTo(buf, at);
            }
        }
    }

    /// <summary>b69: a scale track's static value, or both ends of its quantised range, set to 1: constant 1.</summary>
    private static void PatchScaleToOne(byte[] buf, Track t)
    {
        for (var axis = 0; axis < 3; axis++)
        {
            var at = t.Scl.FloatAt[axis];
            if (at < 0) continue;
            var count = t.Scl.Spl[axis] ? 2 : 1;
            for (var k = 0; k < count; k++, at += 4) BitConverter.GetBytes(1f).CopyTo(buf, at);
        }
    }

    /// <summary>Keep the mapped tracks (patched), drop the rest, re-lay the blocks and point the binding at the
    /// receiver. Byte for byte what the sitting mod's builder writes.</summary>
    private static (int Kept, int Dropped) Rebind(HkTag.Obj a, HkTag.Obj b, Clip clip, Rig receiver,
        Dictionary<string, (double[] Scale, double[] Offset)> map, int receiverBody, HashSet<string>? held)
    {
        if (a["transformOffsets"] is long[] { Length: > 0 } || a["floatOffsets"] is long[] { Length: > 0 })
            throw new InvalidDataException("track offsets");
        var keep = clip.Bones.Select((name, i) => (i, name)).Where(x => map.ContainsKey(x.name)).ToList();
        if (keep.Count < 40) throw new InvalidDataException($"only {keep.Count} shared joints");
        var src = (byte[])a["data"]!;
        var output = new List<byte>(src.Length);
        var blocks = new List<long>();
        var floatBlocks = new List<long>();
        foreach (var (bse, tracks) in clip.Blocks)
        {
            var old = (byte[])src.Clone();
            var start = output.Count;
            blocks.Add(start);
            foreach (var (i, name) in keep)
            {
                var (s, off) = map[name];
                PatchTranslation(old, tracks[i], s, off);
                if (held != null && held.Contains(name)) PatchScaleToOne(old, tracks[i]);
                output.AddRange(old.AsSpan(bse + i * 4, 4).ToArray());
            }
            foreach (var (i, _) in keep)
            {
                var t = tracks[i];
                if ((t.Start - bse) % 4 != 0 || (t.End - bse) % 4 != 0) throw new InvalidDataException("track alignment");
                output.AddRange(old.AsSpan(t.Start, t.End - t.Start).ToArray());
            }
            floatBlocks.Add(output.Count - start);
            while (output.Count % 16 != 0) output.Add(0);
        }
        var oldCount = clip.Bones.Length;
        a["data"] = output.ToArray();
        a["numberOfTransformTracks"] = (long)keep.Count;
        a["maskAndQuantizationSize"] = (long)(4 * keep.Count);
        a["blockOffsets"] = blocks.ToArray();
        a["floatBlockOffsets"] = floatBlocks.ToArray();
        // Havok keeps one annotation track per transform track; keep them in step (empty in the paps seen so far).
        if (a["annotationTracks"] is IList { Count: > 0 } ann)
        {
            if (ann.Count != oldCount) throw new InvalidDataException("annotation tracks");
            a["annotationTracks"] = keep.Select(x => ann[x.i]).Cast<HkTag.Obj>().ToArray();
        }
        b["transformTrackToBoneIndices"] = keep.Select(x => (long)receiver.Index[x.name]).ToArray();
        b["originalSkeletonName"] = $"c{receiverBody:D4}_0:mdl:n_root";
        return (keep.Count, oldCount - keep.Count);
    }
}

/// <summary>
/// b59: Havok binary tagfile (magic 1E0DB0CA CEFA11D0), the container inside .sklb and .pap. Objects follow one another
/// and refer to each other by index, so the whole graph is read into memory and written back from it. A clean C# port of
/// the Enceladeum tagfile reader and writer.
/// </summary>
public sealed class HkTag
{
    private const int TByte = 1, TInt = 2, TReal = 3, TV4 = 4, TV8 = 5, TV12 = 6, TV16 = 7, TObj = 8, TStruct = 9, TStr = 10;
    private const int TArray = 0x10, TTuple = 0x20;
    private static readonly byte[] Magic = [0x1e, 0x0d, 0xb0, 0xca, 0xce, 0xfa, 0x11, 0xd0];

    public sealed record Member(string Name, int Type, int Tuple, string? Class);
    public sealed class Class
    {
        public string Name = "";
        public int Ver, Parent;
        public readonly List<Member> Members = new();
    }

    /// <summary>An object or inline struct: member name -> value (byte, long, float, float[], string, Obj, or an array
    /// of those: byte[], long[], float[], float[][], string?[], Obj?[]).</summary>
    public sealed class Obj
    {
        public int Cls;
        public string ClassName = "";
        public readonly Dictionary<string, object?> V = new(StringComparer.Ordinal);
        public object? this[string key]
        {
            get => V.TryGetValue(key, out var v) ? v : null;
            set => V[key] = value;
        }
    }

    private sealed class Ref(int i) { public readonly int I = i; }

    public readonly List<Class?> Classes = [null];
    public readonly List<Obj> Objects = new();
    private int _version;

    /// <summary>The first named variant of the root level container whose class is <paramref name="className"/>.</summary>
    public Obj Container(string className)
    {
        var root = Objects.First(o => Classes[o.Cls]!.Name == "hkRootLevelContainer");
        foreach (var nv in (IList)root["namedVariants"]!)
        {
            var v = (Obj)nv!;
            if ((string?)v["className"] == className || (v["variant"] is Obj o && Classes[o.Cls]!.Name == className))
                return (Obj)v["variant"]!;
        }
        throw new InvalidDataException($"no {className}");
    }

    // ---- reading ----

    private byte[] _b = [];
    private int _o;
    private readonly List<string?> _strings = ["", null];
    private readonly List<Obj?> _remembered = [null];

    public static HkTag Read(byte[] data)
    {
        var t = new HkTag { _b = data };
        var at = data.AsSpan().IndexOf(Magic);
        if (at < 0) throw new InvalidDataException("no havok tagfile");
        t._o = at + 8;
        t.ReadAll();
        t._b = [];
        return t;
    }

    private long Int()
    {
        int c = _b[_o++];
        long v = (c & 0x7f) >> 1;
        var neg = (c & 1) != 0;
        var shift = 6;
        while ((c & 0x80) != 0)
        {
            c = _b[_o++];
            v |= (long)(c & 0x7f) << shift;
            shift += 7;
        }
        return neg ? -v : v;
    }

    private string? Str()
    {
        var n = (int)Int();
        if (n <= 0) return _strings[-n];
        var s = Encoding.Latin1.GetString(_b, _o, n);
        _o += n;
        _strings.Add(s);
        return s;
    }

    private void Meta()
    {
        var c = new Class { Name = Str()!, Ver = (int)Int(), Parent = (int)Int() };
        var n = (int)Int();
        for (var i = 0; i < n; i++)
        {
            var name = Str()!;
            var t = (int)Int();
            var tup = (t & TTuple) != 0 ? (int)Int() : 0;
            var cn = (t & 0xf) is TObj or TStruct ? Str() : null;
            c.Members.Add(new Member(name, t, tup, cn));
        }
        Classes.Add(c);
    }

    private List<Member> AllMembers(int ci)
    {
        var c = Classes[ci]!;
        var list = c.Parent != 0 ? AllMembers(c.Parent) : new List<Member>();
        list.AddRange(c.Members);
        return list;
    }

    private int ClassId(string? name)
    {
        for (var i = 1; i < Classes.Count; i++) if (Classes[i]!.Name == name) return i;
        throw new InvalidDataException($"class {name}");
    }

    private bool[] Bits(int n)
    {
        var nb = (n + 7) / 8;
        var r = new bool[n];
        for (var i = 0; i < n; i++) r[i] = (_b[_o + i / 8] >> (i % 8) & 1) != 0;
        _o += nb;
        return r;
    }

    private static int VecLen(int b) => b switch { TV4 => 4, TV8 => 8, TV12 => 12, _ => 16 };

    private object? Value(int t, int tup, string? cn)
    {
        var b = t & 0xf;
        if ((t & TArray) != 0) return Arr(b, cn, (int)Int());
        if ((t & TTuple) != 0) return Arr(b, cn, tup);
        switch (b)
        {
            case TByte: return _b[_o++];
            case TInt: return Int();
            case TReal: { var f = BitConverter.ToSingle(_b, _o); _o += 4; return f; }
            case TV4 or TV8 or TV12 or TV16: return Floats(VecLen(b));
            case TObj: return new Ref((int)Int());
            case TStruct: return Struct(ClassId(cn));
            case TStr: return Str();
            default: return null;
        }
    }

    private float[] Floats(int n)
    {
        var r = new float[n];
        for (var i = 0; i < n; i++) r[i] = BitConverter.ToSingle(_b, _o + 4 * i);
        _o += 4 * n;
        return r;
    }

    private object Arr(int b, string? cn, int n)
    {
        switch (b)
        {
            case TByte: { var r = _b[_o..(_o + n)]; _o += n; return r; }
            case TInt:
            {
                if (n == 0) return Array.Empty<long>();
                Int();   // element width hint
                var r = new long[n];
                for (var i = 0; i < n; i++) r[i] = Int();
                return r;
            }
            case TReal: return Floats(n);
            case TV4 or TV8 or TV12 or TV16:
            {
                var k = VecLen(b);
                var r = new float[n][];
                for (var i = 0; i < n; i++) r[i] = Floats(k);
                return r;
            }
            case TObj: { var r = new object?[n]; for (var i = 0; i < n; i++) r[i] = new Ref((int)Int()); return r; }
            case TStr: { var r = new string?[n]; for (var i = 0; i < n; i++) r[i] = Str(); return r; }
            case TStruct: return StructArray(ClassId(cn), n);
            default: throw new InvalidDataException($"array of type {b}");
        }
    }

    private Obj[] StructArray(int ci, int n)
    {
        var mem = AllMembers(ci);
        var pres = Bits(mem.Count);
        var outp = new Obj[n];
        for (var i = 0; i < n; i++) outp[i] = new Obj { Cls = ci, ClassName = Classes[ci]!.Name };
        for (var m = 0; m < mem.Count; m++)
        {
            if (!pres[m]) continue;
            var (name, t, tup, cn) = mem[m];
            if ((t & (TArray | TTuple)) == 0)
            {
                var col = (IList)Arr(t & 0xf, cn, n);
                for (var i = 0; i < n; i++) outp[i].V[name] = col[i];
            }
            else
                for (var i = 0; i < n; i++) outp[i].V[name] = Value(t, tup, cn);
        }
        return outp;
    }

    private Obj Struct(int ci)
    {
        var o = new Obj { Cls = ci, ClassName = Classes[ci]!.Name };
        var mem = AllMembers(ci);
        var pres = Bits(mem.Count);
        for (var m = 0; m < mem.Count; m++)
            if (pres[m]) o.V[mem[m].Name] = Value(mem[m].Type, mem[m].Tuple, mem[m].Class);
        return o;
    }

    private void ReadAll()
    {
        if (Int() != 1) throw new InvalidDataException("tagfile header");
        _version = (int)Int();
        while (true)
        {
            var tag = Int();
            if (tag == 7) break;
            if (tag == 2) { Meta(); continue; }
            if (tag is not (3 or 4)) throw new InvalidDataException($"tag {tag} at {_o}");
            var o = Struct((int)Int());
            Objects.Add(o);
            if (tag == 4) _remembered.Add(o);
        }
        foreach (var o in Objects) Resolve(o);
    }

    private object? Resolve(object? v)
    {
        switch (v)
        {
            case Ref r: return _remembered[r.I];
            case Obj o:
                foreach (var k in o.V.Keys.ToList()) o.V[k] = Resolve(o.V[k]);
                return o;
            case Obj[] objs:   // before object?[]: array covariance would match it there
                foreach (var x in objs) Resolve(x);
                return objs;
            case object?[] arr:
                for (var i = 0; i < arr.Length; i++) arr[i] = Resolve(arr[i]);
                return arr;
            default: return v;
        }
    }

    // ---- writing ----

    private MemoryStream _w = null!;
    private Dictionary<Obj, int> _ids = null!;
    private Dictionary<string, int> _wstr = null!;
    private int _nextStr;

    private void P(long v)
    {
        var sign = v < 0 ? 1 : 0;
        v = Math.Abs(v);
        var c = (int)((v & 63) << 1) | sign;
        v >>= 6;
        while (v != 0) { _w.WriteByte((byte)(c | 128)); c = (int)(v & 127); v >>= 7; }
        _w.WriteByte((byte)c);
    }

    private void S(string? s)
    {
        if (s == null) { P(-1); return; }
        if (_wstr.TryGetValue(s, out var i)) { P(-i); return; }
        var b = Encoding.Latin1.GetBytes(s);
        _wstr[s] = _nextStr++;
        P(b.Length);
        _w.Write(b);
    }

    private void F(float f) => _w.Write(BitConverter.GetBytes(f));

    public byte[] Write()
    {
        _w = new MemoryStream();
        _ids = new Dictionary<Obj, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < Objects.Count; i++) _ids[Objects[i]] = i + 1;
        _wstr = new Dictionary<string, int>(StringComparer.Ordinal) { [""] = 0 };
        _nextStr = 2;
        _w.Write(Magic);
        P(1); P(_version);
        for (var ci = 1; ci < Classes.Count; ci++)
        {
            var c = Classes[ci]!;
            P(2); S(c.Name); P(c.Ver); P(c.Parent); P(c.Members.Count);
            foreach (var (n, t, tu, cn) in c.Members)
            {
                S(n); P(t);
                if ((t & TTuple) != 0) P(tu);
                if ((t & 15) is TObj or TStruct) S(cn);
            }
        }
        foreach (var o in Objects) { P(4); P(o.Cls); WStruct(o, o.Cls); }
        P(7);
        return _w.ToArray();
    }

    private void WBits(IReadOnlyList<bool> seq)
    {
        var a = new byte[(seq.Count + 7) / 8];
        for (var i = 0; i < seq.Count; i++) if (seq[i]) a[i / 8] |= (byte)(1 << (i % 8));
        _w.Write(a);
    }

    private void WStruct(Obj o, int ci)
    {
        var mem = AllMembers(ci);
        WBits(mem.Select(m => o.V.ContainsKey(m.Name)).ToList());
        foreach (var m in mem)
            if (o.V.TryGetValue(m.Name, out var v)) WValue(v, m.Type, m.Class);
    }

    private void WValue(object? v, int t, string? cn)
    {
        var b = t & 15;
        if ((t & TArray) != 0) { var l = (IList)v!; P(l.Count); WArr(l, b, cn); return; }
        if ((t & TTuple) != 0) { WArr((IList)v!, b, cn); return; }
        switch (b)
        {
            case TByte: _w.WriteByte(Convert.ToByte(v)); break;
            case TInt: P(Convert.ToInt64(v)); break;
            case TReal: F(Convert.ToSingle(v)); break;
            case TV4 or TV8 or TV12 or TV16: foreach (var f in (float[])v!) F(f); break;
            case TObj: P(v == null ? 0 : _ids[(Obj)v]); break;
            case TStruct: WStruct((Obj)v!, ClassId(cn)); break;
            case TStr: S((string?)v); break;
        }
    }

    private void WArr(IList vs, int b, string? cn)
    {
        switch (b)
        {
            case TByte:
                foreach (var x in vs) _w.WriteByte(Convert.ToByte(x));
                return;
            case TInt:
                if (vs.Count == 0) return;
                P(4);
                foreach (var x in vs) P(Convert.ToInt64(x));
                return;
            case TStruct:
            {
                var mem = AllMembers(ClassId(cn));
                var objs = vs.Cast<Obj>().ToList();
                var present = mem.Select(m => objs.Any(o => o.V.ContainsKey(m.Name))).ToList();
                WBits(present);
                for (var i = 0; i < mem.Count; i++)
                {
                    if (!present[i]) continue;
                    var (n, t, _, c) = mem[i];
                    var col = objs.Select(o => o.V[n]).ToList();
                    if ((t & 48) == 0) WArr(col, t & 15, c);
                    else foreach (var x in col) WValue(x, t, c);
                }
                return;
            }
            default:
                foreach (var x in vs) WValue(x, b, cn);
                return;
        }
    }
}
