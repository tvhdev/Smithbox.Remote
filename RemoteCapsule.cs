using StudioCore.Editors.MapEditor;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;

namespace StudioCore.Utilities.Remote;

/// <summary>
///     Shared core of capsule-path, capsule-path-batch, reach and fall-edges seed=: the grid of cells (cell + floor height = state),
///     the movement rules of the capsule (step, slope, jump down, capsule fits) and a search (A* with a goal, or the full flood without one).
/// </summary>
public static partial class RemoteControl
{
    private record struct CNode(int Ix, int Iz, float Y, float G, int Parent);

    /// <summary>Result of a search: the states reached, with parent links</summary>
    private sealed class CapsuleSearch
    {
        public readonly List<CNode> Nodes = new();
        public readonly Dictionary<(int, int, int), int> Index = new();
        public int Goal = -1, Best, Expanded;
        public float BestH = float.MaxValue;
        public bool Truncated;
    }

    private sealed class CapsuleGrid
    {
        public readonly FirstPersonCollisionSet Set = new();
        public readonly Vector3 Lo, Hi;
        public readonly float Res, Radius, Height, StepH, TanSlope, Drop, DropCost;
        public readonly bool Cover;
        public readonly int Nx, Nz;
        public readonly FirstPersonMoveSettings Settings;
        public readonly FirstPersonCapsule Upper;

        private readonly Dictionary<long, float[]> Floors = new();
        private readonly Dictionary<(int, int, int), bool> Fit = new();

        private static readonly (int, int)[] Dirs = { (1, 0), (-1, 0), (0, 1), (0, -1), (1, 1), (1, -1), (-1, 1), (-1, -1) };

        public CapsuleGrid(FirstPersonCollisionSet source, Vector3 lo, Vector3 hi, float res, float radius, float height, float stepH, float slopeDeg,
            float drop, float dropCost, bool cover = false)
        {
            Cover = cover;
            Lo = lo;
            Hi = hi;
            Res = res;
            Radius = radius;
            Height = height;
            StepH = stepH;
            Drop = drop;
            DropCost = dropCost;
            Nx = (int)MathF.Ceiling((hi.X - lo.X) / res) + 1;
            Nz = (int)MathF.Ceiling((hi.Z - lo.Z) / res) + 1;
            source.CopyNearby(lo - new Vector3(2), hi + new Vector3(2), Set);

            var settings = FirstPersonMoveSettings.Default;
            settings.StepHeight = stepH;
            settings.MaxSlopeCos = MathF.Cos(slopeDeg * Deg);
            Settings = settings;
            TanSlope = MathF.Tan(slopeDeg * Deg);
            // The part above the step height: what is lower is stepped onto, as the walking controller does
            Upper = new FirstPersonCapsule(radius, MathF.Max(2 * radius + 0.01f, height - stepH));
        }

        public Vector3 Pos(int ix, int iz, float y) => new(Lo.X + ix * Res, y, Lo.Z + iz * Res);

        private static int YKey(float y) => (int)MathF.Round(y * 4);

        /// <summary>
        ///     The floors of a cell: one ray down at the cell centre, or with cover=true also at four points around it (a gap in the
        ///     collision narrower than a cell, such as between stair treads, then doesn't make the cell without ground; floors closer than 4 cm are one)
        /// </summary>
        public float[] FloorsAt(int ix, int iz)
        {
            var key = (long)ix * Nz + iz;
            if (Floors.TryGetValue(key, out var f))
                return f;

            var list = new List<float>();
            var cx = Lo.X + ix * Res;
            var cz = Lo.Z + iz * Res;
            var offsets = Cover ? new[] { (0f, 0f), (0.35f, 0.35f), (-0.35f, 0.35f), (0.35f, -0.35f), (-0.35f, -0.35f) } : new[] { (0f, 0f) };
            foreach (var (ox, oz) in offsets)
            {
                var o = new Vector3(cx + ox * Res, Hi.Y, cz + oz * Res);
                for (var k = 0; k < 24 && o.Y > Lo.Y; k++)
                {
                    if (!Set.RayCast(o, -Vector3.UnitY, o.Y - Lo.Y, out var h))
                        break;
                    if (Settings.CanStandOn(h) && !list.Any(y => MathF.Abs(y - h.Point.Y) < 0.04f))
                        list.Add(h.Point.Y);
                    o = h.Point - new Vector3(0, 0.02f, 0);
                }
            }

            list.Sort((a, b) => b.CompareTo(a));
            return Floors[key] = list.ToArray();
        }

        public bool Fits(int ix, int iz, float y)
        {
            var k = (ix, iz, YKey(y));
            if (Fit.TryGetValue(k, out var ok))
                return ok;

            ok = !Upper.Overlaps(Set, Pos(ix, iz, y + 0.02f + StepH), 0.02f, out _);
            Fit[k] = ok;
            return ok;
        }

        public float FloorNear(int ix, int iz, float y, float up, float down)
        {
            var best = float.NaN;
            foreach (var fy in FloorsAt(ix, iz))
            {
                var dy = fy - y;
                if (dy <= up && dy >= -down && (float.IsNaN(best) || MathF.Abs(dy) < MathF.Abs(best - y)))
                    best = fy;
            }

            return best;
        }

        /// <summary>The floor below from, in the nearest cell where the capsule fits (ring search around the cell)</summary>
        public bool FindStart(Vector3 from, out int startX, out int startZ, out float startY)
        {
            var six = (int)MathF.Round((from.X - Lo.X) / Res);
            var siz = (int)MathF.Round((from.Z - Lo.Z) / Res);
            startX = startZ = -1;
            startY = float.NaN;
            var ring = (int)MathF.Ceiling(2 * Radius / Res);

            for (var r = 0; r <= ring && float.IsNaN(startY); r++)
            {
                for (var dx = -r; dx <= r && float.IsNaN(startY); dx++)
                for (var dz = -r; dz <= r && float.IsNaN(startY); dz++)
                {
                    if (Math.Max(Math.Abs(dx), Math.Abs(dz)) != r)
                        continue;
                    int ix = six + dx, iz = siz + dz;
                    if (ix < 0 || iz < 0 || ix >= Nx || iz >= Nz)
                        continue;
                    var fy = FloorsAt(ix, iz).Where(y => y <= from.Y + 0.5f).DefaultIfEmpty(float.NaN).Max();
                    if (!float.IsNaN(fy) && Fits(ix, iz, fy))
                        (startX, startZ, startY) = (ix, iz, fy);
                }
            }

            return !float.IsNaN(startY);
        }

        /// <summary>
        ///     A* towards isGoal (with heuristic h), or the full flood of everything reachable (isGoal == null). Every state is a floor of a cell where the capsule fits.
        /// </summary>
        public IEnumerator Search(IEnumerable<(int Ix, int Iz, float Y)> starts, Func<Vector3, bool> isGoal, Func<Vector3, float> h, int maxNodes, CapsuleSearch s)
        {
            var closed = new HashSet<int>();
            var open = new PriorityQueue<int, float>();
            foreach (var (sx, sz, sy) in starts)
            {
                var key = (sx, sz, YKey(sy));
                if (s.Index.ContainsKey(key))
                    continue;
                s.Index[key] = s.Nodes.Count;
                s.Nodes.Add(new CNode(sx, sz, sy, 0, -1));
                open.Enqueue(s.Nodes.Count - 1, h(Pos(sx, sz, sy)));
            }

            while (open.TryDequeue(out var id, out _))
            {
                if (!closed.Add(id))
                    continue;

                var n = s.Nodes[id];
                var p = Pos(n.Ix, n.Iz, n.Y);

                if (isGoal != null && isGoal(p))
                {
                    s.Goal = id;
                    break;
                }

                var hn = h(p);
                if (hn < s.BestH)
                {
                    s.BestH = hn;
                    s.Best = id;
                }

                if (++s.Expanded > maxNodes)
                {
                    s.Truncated = true;
                    break;
                }

                if (s.Expanded % 1500 == 0)
                    yield return null;

                foreach (var (dx, dz) in Dirs)
                {
                    int jx = n.Ix + dx, jz = n.Iz + dz;
                    if (jx < 0 || jz < 0 || jx >= Nx || jz >= Nz)
                        continue;

                    var diagonal = dx != 0 && dz != 0;
                    var hd = Res * (diagonal ? 1.41421f : 1f);
                    var up = StepH + hd * TanSlope;
                    var fy = FloorNear(jx, jz, n.Y, up, up + Drop);

                    if (float.IsNaN(fy) || !Fits(jx, jz, fy))
                        continue;

                    // A jump down (more than walking allows): the capsule must also fit at the destination cell at the height it leaves from
                    var fall = n.Y - fy;
                    var isDrop = fall > up + 1e-3f;
                    if (isDrop && !Fits(jx, jz, n.Y))
                        continue;

                    // No cutting corners: both cells beside a diagonal step must be walkable too
                    if (diagonal)
                    {
                        var a = FloorNear(n.Ix + dx, n.Iz, n.Y, up, up + Drop);
                        var b = FloorNear(n.Ix, n.Iz + dz, n.Y, up, up + Drop);
                        if (float.IsNaN(a) || float.IsNaN(b) || !Fits(n.Ix + dx, n.Iz, a) || !Fits(n.Ix, n.Iz + dz, b))
                            continue;
                    }

                    var nodeKey = (jx, jz, YKey(fy));
                    var g = n.G + MathF.Sqrt(hd * hd + (fy - n.Y) * (fy - n.Y)) + (isDrop ? fall * DropCost : 0f);

                    if (s.Index.TryGetValue(nodeKey, out var jid))
                    {
                        if (closed.Contains(jid) || s.Nodes[jid].G <= g)
                            continue;
                        s.Nodes[jid] = new CNode(jx, jz, fy, g, id);
                    }
                    else
                    {
                        jid = s.Nodes.Count;
                        s.Nodes.Add(new CNode(jx, jz, fy, g, id));
                        s.Index[nodeKey] = jid;
                    }

                    open.Enqueue(jid, g + h(Pos(jx, jz, fy)));
                }
            }
        }

        /// <summary>The feet positions from the start to node id</summary>
        public List<Vector3> PathTo(CapsuleSearch s, int id)
        {
            var path = new List<Vector3>();
            for (var i = id; i >= 0; i = s.Nodes[i].Parent)
                path.Add(Pos(s.Nodes[i].Ix, s.Nodes[i].Iz, s.Nodes[i].Y));
            path.Reverse();
            return path;
        }

        /// <summary>Jumps on a path: a step down by more than walking allows (stepHeight plus slope over the horizontal distance)</summary>
        public List<(Vector3 At, Vector3 Land, float Fall)> DropsOf(List<Vector3> feetPath)
        {
            var list = new List<(Vector3, Vector3, float)>();
            for (var i = 1; i < feetPath.Count; i++)
            {
                var fallH = feetPath[i - 1].Y - feetPath[i].Y;
                var dx = feetPath[i].X - feetPath[i - 1].X;
                var dz = feetPath[i].Z - feetPath[i - 1].Z;
                if (fallH > StepH + MathF.Sqrt(dx * dx + dz * dz) * TanSlope + 1e-3f)
                    list.Add((feetPath[i - 1], feetPath[i], fallH));
            }

            return list;
        }

        /// <summary>What stops the capsule on the straight way from p towards target (no ground, too steep, capsule hits something)</summary>
        public JsonObject Blocked(Vector3 p, Vector3 target, string fallbackReason)
        {
            var blocked = new JsonObject { ["reason"] = fallbackReason };
            var d = new Vector3(target.X - p.X, 0, target.Z - p.Z);

            if (d.LengthSquared() > 1e-6f)
            {
                d = Vector3.Normalize(d);
                var y = p.Y;
                for (var s = 0.1f; s <= 3f; s += 0.1f)
                {
                    var q = p + d * s;
                    var up = StepH + 0.1f * TanSlope;
                    var floorOk = Set.RayCast(new Vector3(q.X, y + up + 0.1f, q.Z), -Vector3.UnitY, 2 * up + 0.3f + Drop, out var fh);

                    if (!floorOk)
                    {
                        blocked["reason"] = "no floor";
                        blocked["point"] = ToJson(new Vector3(q.X, y, q.Z));
                        break;
                    }

                    if (!Settings.CanStandOn(fh))
                    {
                        blocked["reason"] = "too steep or slippery";
                        blocked["point"] = ToJson(fh.Point);
                        blocked["part"] = fh.Mesh?.PartName;
                        break;
                    }

                    var c = CapsuleContact(Set, new Vector3(q.X, fh.Point.Y + 0.02f + StepH, q.Z), Radius, Upper.Height);
                    if (c.Depth > 0.02f)
                    {
                        blocked["reason"] = "capsule collides";
                        blocked["point"] = ToJson(c.Point);
                        blocked["part"] = c.Part;
                        blocked["depth"] = Round(c.Depth);
                        break;
                    }

                    y = fh.Point.Y;
                }
            }

            return blocked;
        }

        /// <summary>
        ///     Room beside the capsule: rays across the walking direction (45 to 135 degrees off it), so steps ahead or behind don't count as narrow
        /// </summary>
        public float Clearance(Vector3 feet, Vector3 along, out string part, out Vector3 point)
        {
            var best = Radius + 2f;
            part = null;
            point = feet;
            var baseAngle = MathF.Atan2(along.X, along.Z);
            foreach (var hy in new[] { StepH + 0.25f, Height * 0.5f, Height - 0.1f })
            {
                foreach (var off in new[] { 45f, 67.5f, 90f, 112.5f, 135f, -45f, -67.5f, -90f, -112.5f, -135f })
                {
                    var a = baseAngle + off * Deg;
                    if (Set.RayCast(feet + new Vector3(0, hy, 0), new Vector3(MathF.Sin(a), 0, MathF.Cos(a)), best, out var h) && h.Distance < best)
                    {
                        best = h.Distance;
                        part = h.Mesh?.PartName;
                        point = h.Point;
                    }
                }
            }

            return best - Radius;
        }

        public (float Dist, string Part) Side(Vector3 feet, Vector3 dir)
        {
            var best = 20f;
            string part = null;
            foreach (var hy in new[] { StepH + 0.25f, Height * 0.5f })
            {
                if (Set.RayCast(feet + new Vector3(0, hy, 0), dir, best, out var h) && h.Distance < best)
                {
                    best = h.Distance;
                    part = h.Mesh?.PartName;
                }
            }

            return (best, part);
        }

        /// <summary>Feet points about every 0.5 m (and the last)</summary>
        public static JsonArray SamplePath(List<Vector3> feetPath)
        {
            var points = new JsonArray();
            var since = 1e9f;
            for (var i = 0; i < feetPath.Count; i++)
            {
                since += i > 0 ? Vector3.Distance(feetPath[i - 1], feetPath[i]) : 0;
                if (since >= 0.5f || i == feetPath.Count - 1)
                {
                    points.Add(ToJson(feetPath[i]));
                    since = 0;
                }
            }

            return points;
        }

        /// <summary>Narrow places on a path: runs of nodes where the room beside the capsule is below narrow, one entry per run at its narrowest node</summary>
        public (JsonArray List, float MinClearance) NarrowOf(List<Vector3> feetPath, float narrow)
        {
            var clear = new List<(float c, string part, Vector3 pt)>();
            for (var i = 0; i < feetPath.Count; i++)
            {
                var a = feetPath[Math.Max(0, i - 2)];
                var b = feetPath[Math.Min(feetPath.Count - 1, i + 2)];
                var along = new Vector3(b.X - a.X, 0, b.Z - a.Z);
                var c = Clearance(feetPath[i], along.LengthSquared() > 1e-6f ? Vector3.Normalize(along) : Vector3.UnitZ, out var part, out var pt);
                clear.Add((c, part, pt));
            }

            var list = new JsonArray();
            var minClear = clear.Count > 0 ? clear.Min(c => c.c) : 0;

            for (var i = 0; i < clear.Count; i++)
            {
                if (clear[i].c >= narrow)
                    continue;

                var j = i;
                while (j + 1 < clear.Count && clear[j + 1].c < narrow)
                    j++;

                var k = Enumerable.Range(i, j - i + 1).OrderBy(x => clear[x].c).First();
                var a = feetPath[Math.Max(0, k - 2)];
                var b = feetPath[Math.Min(feetPath.Count - 1, k + 2)];
                var d = new Vector3(b.X - a.X, 0, b.Z - a.Z);
                d = d.LengthSquared() > 1e-6f ? Vector3.Normalize(d) : Vector3.UnitZ;
                var right = new Vector3(d.Z, 0, -d.X);
                var l = Side(feetPath[k], -right);
                var r = Side(feetPath[k], right);
                var span = 0f;
                for (var x = i + 1; x <= j; x++)
                    span += Vector3.Distance(feetPath[x - 1], feetPath[x]);

                list.Add(new JsonObject
                {
                    ["at"] = ToJson(feetPath[k]),
                    ["clearance"] = Round(clear[k].c),
                    ["width"] = Round(l.Dist + r.Dist),
                    ["left"] = new JsonObject { ["dist"] = Round(l.Dist), ["part"] = l.Part },
                    ["right"] = new JsonObject { ["dist"] = Round(r.Dist), ["part"] = r.Part },
                    ["nearest"] = new JsonObject { ["part"] = clear[k].part, ["point"] = ToJson(clear[k].pt) },
                    ["length"] = Round(span),
                });
                i = j;
            }

            return (list, minClear);
        }

        /// <summary>
        ///     Walks the path with Smithbox's first person controller (the same capsule) and writes status (arrived, stuck, fell, aborted), steps, at
        ///     and on failure the contact into sim
        /// </summary>
        public IEnumerator Simulate(List<Vector3> feetPath, JsonObject sim)
        {
            var waypoints = new List<Vector3>();
            var acc = 0f;
            for (var i = 1; i < feetPath.Count; i++)
            {
                acc += Vector3.Distance(feetPath[i - 1], feetPath[i]);
                if (acc >= 1f || i == feetPath.Count - 1)
                {
                    waypoints.Add(feetPath[i]);
                    acc = 0;
                }
            }

            var ctrl = new FirstPersonController(new FirstPersonCapsule(Radius, Height), Settings);
            ctrl.Reset(feetPath[0] + new Vector3(0, 0.05f, 0));
            var status = "arrived";
            var wi = 0;
            var steps = 0;
            var bestD = float.MaxValue;
            var sinceBest = 0;

            while (wi < waypoints.Count)
            {
                var target = waypoints[wi];
                var d = target - ctrl.Feet;
                d.Y = 0;
                var dist = d.Length();

                if (dist < 0.3f)
                {
                    wi++;
                    bestD = float.MaxValue;
                    sinceBest = 0;
                    continue;
                }

                if (dist < bestD - 0.03f)
                {
                    bestD = dist;
                    sinceBest = 0;
                }
                else if (++sinceBest > 60)
                {
                    status = "stuck";
                    break;
                }

                ctrl.Step(Set, new FirstPersonInput { Move = d / dist });

                if (ctrl.Feet.Y < target.Y - 4)
                {
                    status = "fell";
                    break;
                }

                if (++steps > 30000)
                {
                    status = "aborted";
                    break;
                }

                if (steps % 300 == 0)
                    yield return null;
            }

            sim["status"] = status;
            sim["steps"] = steps;
            sim["seconds"] = Round(steps / 60f);
            sim["at"] = ToJson(ctrl.Feet);
            sim["waypoint"] = wi;
            sim["waypoints"] = waypoints.Count;

            if (status != "arrived")
            {
                var c = CapsuleContact(Set, ctrl.Feet + new Vector3(0, 0.01f, 0), Radius + 0.05f, Height);
                sim["contact"] = new JsonObject { ["part"] = c.Part, ["point"] = ToJson(c.Point), ["depth"] = Round(c.Depth) };
            }
        }
    }
}
