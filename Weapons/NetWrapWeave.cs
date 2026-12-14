using System;

namespace Y4NGZUpgrades.Weapons
{
    /// <summary>
    /// Weaves the rope net wrapped round a caught body, in metres in the body's frame (X side, Y up, Z forward).
    /// The net lies on the hull of the body's bulk: planes in <see cref="Directions"/> fixed directions, each
    /// leaving the outermost <see cref="NetGunRules.WrapLooseShare"/> of the body's points outside, pushed out
    /// by the rope's stand-off. Rows of knots circle the hull at even
    /// steps down it, from a small crown ring round the top (round a ridge along the top of a long body) to
    /// the hem on the ground. The crown row spaces its knots evenly; every row below puts a knot under each
    /// gap of the row above, joins knots that come too close and adds knots where they drift too far apart,
    /// so the ropes cross in diamonds of one size on any body. A rope closes the crown and another runs round
    /// the hem. Reuses its buffers: a weave allocates only for a net larger than any before it.
    /// </summary>
    internal sealed class NetWrapWeave
    {
        private const int Azimuths = 16;
        private const int Rings = 9;
        /// <summary>Hull directions: <see cref="Rings"/> rings of <see cref="Azimuths"/> and the two poles.</summary>
        internal const int Directions = Azimuths * Rings + 2;
        private const int Up = Directions - 2;
        private const int Down = Directions - 1;
        private const int Equator = Azimuths * (Rings / 2);
        private const int Right = Equator;
        private const int Forward = Equator + Azimuths / 4;
        private const int Left = Equator + Azimuths / 2;
        private const int Back = Equator + 3 * Azimuths / 4;
        /// <summary>Body points that shape the hull; a body with more is read at an even stride.</summary>
        private const int MaxHullPoints = 1024;
        /// <summary>Reaches kept per direction: enough for the loose share of <see cref="MaxHullPoints"/> and one more.</summary>
        private const int Farthest = 24;
        /// <summary>Hull sections cut round the body, each from straight up to straight down in <see cref="Steps"/> turns.</summary>
        private const int Columns = 72;
        private const int Steps = 24;
        private const int ColumnPoints = Steps + 1;
        /// <summary>Share of a long body's half width its ridge ends keep from the hull's sides.</summary>
        private const float RidgeMargin = 0.4f;
        private const float RopeUvLeft = 0.01f;
        private const float RopeUvSide = 0.144f;
        private const float RopeUvPerMeter = 3f;
        /// <summary>A knot's radius over the rope's.</summary>
        internal const float KnotRadiusScale = 1.2f;
        /// <summary>Floats per vertex in <see cref="Vertices"/>: position 3, normal 3, tangent 4, rope texture coordinate 2.</summary>
        internal const int VertexFloats = 12;

        private static readonly float[] DirX = new float[Directions];
        private static readonly float[] DirY = new float[Directions];
        private static readonly float[] DirZ = new float[Directions];
        private static readonly float[] StepCos = new float[ColumnPoints];
        private static readonly float[] StepSin = new float[ColumnPoints];

        /// <summary>A knot: where it sits, its section coordinate and the run of knots in the row below it is roped to.</summary>
        private struct Knot
        {
            internal float X, Y, Z, Column;
            /// <summary>On the hem: the row has reached the ground on both sections round it.</summary>
            internal bool Grounded;
            internal int AboveFirst, AboveCount;
        }

        /// <summary>
        /// A capsule the net keeps out of: the upright line from (X, Y, Z) to (X, YEnd, Z), in the body
        /// points' units, and every point within <see cref="Radius"/> metres of it. The hull is pushed out
        /// round it; a rope between two knots dips up to 5 cm inside. The default has no radius and clears
        /// nothing.
        /// </summary>
        internal readonly struct ClearZone
        {
            internal readonly float X, Y, YEnd, Z, Radius;

            internal ClearZone(float x, float y, float yEnd, float z, float radius)
            {
                X = x; Y = y; YEnd = yEnd; Z = z; Radius = radius;
            }
        }

        private readonly float[] _support = new float[Directions];
        private readonly float[] _farthest = new float[Directions * Farthest];
        private readonly float[] _slack = new float[Directions];
        private readonly float[] _outward = new float[Directions];
        private readonly float[] _columnX = new float[Columns * ColumnPoints];
        private readonly float[] _columnY = new float[Columns * ColumnPoints];
        private readonly float[] _columnZ = new float[Columns * ColumnPoints];
        private readonly float[] _columnArc = new float[Columns * ColumnPoints];
        private readonly int[] _columnCount = new int[Columns];
        private readonly float[] _rowX = new float[Columns];
        private readonly float[] _rowY = new float[Columns];
        private readonly float[] _rowZ = new float[Columns];
        private readonly float[] _rowArc = new float[Columns];
        private float _rowLength;
        private readonly bool[] _rowGrounded = new bool[Columns];
        private Knot[] _row = new Knot[128];
        private Knot[] _above = new Knot[128];
        private Knot[] _spare = new Knot[128];
        private float[] _vertices = new float[4096 * VertexFloats];
        private int[] _triangles = new int[4096 * 3];
        private float _clearX, _clearLow, _clearHigh, _clearZ, _clearRadius;

        static NetWrapWeave()
        {
            for (int ring = 0; ring < Rings; ring++)
            {
                double elevation = Math.PI * (ring + 1) / (Rings + 1) - Math.PI / 2.0;
                for (int a = 0; a < Azimuths; a++)
                {
                    double azimuth = 2.0 * Math.PI * a / Azimuths;
                    int k = ring * Azimuths + a;
                    DirX[k] = (float)(Math.Cos(elevation) * Math.Cos(azimuth));
                    DirY[k] = (float)Math.Sin(elevation);
                    DirZ[k] = (float)(Math.Cos(elevation) * Math.Sin(azimuth));
                }
            }
            for (int a = 0; a < Azimuths; a++)
                DirY[Equator + a] = 0f;
            SetAxis(Right, 1f, 0f, 0f);
            SetAxis(Left, -1f, 0f, 0f);
            SetAxis(Forward, 0f, 0f, 1f);
            SetAxis(Back, 0f, 0f, -1f);
            SetAxis(Up, 0f, 1f, 0f);
            SetAxis(Down, 0f, -1f, 0f);
            for (int m = 0; m < ColumnPoints; m++)
            {
                double elevation = Math.PI / 2.0 - Math.PI * m / Steps;
                StepCos[m] = m == 0 || m == Steps ? 0f : (float)Math.Cos(elevation);
                StepSin[m] = (float)Math.Sin(elevation);
            }
        }

        private static void SetAxis(int k, float x, float y, float z)
        {
            DirX[k] = x; DirY[k] = y; DirZ[k] = z;
        }

        /// <summary>The net's vertices, <see cref="VertexFloats"/> floats each, <see cref="VertexCount"/> of them, positions relative to the body box's centre.</summary>
        internal float[] Vertices => _vertices;
        internal int[] Triangles => _triangles;
        internal int VertexCount { get; private set; }
        internal int IndexCount { get; private set; }
        /// <summary>The body box the net was woven round, in metres: its centre and size.</summary>
        internal float BodyCentreX { get; private set; }
        internal float BodyCentreY { get; private set; }
        internal float BodyCentreZ { get; private set; }
        internal float BodyX { get; private set; }
        internal float BodyY { get; private set; }
        internal float BodyZ { get; private set; }
        /// <summary>The woven net's box, rope included, in metres: its size and its middle in the frame of <see cref="Vertices"/>.</summary>
        internal float NetX { get; private set; }
        internal float NetY { get; private set; }
        internal float NetZ { get; private set; }
        internal float NetCentreX { get; private set; }
        internal float NetCentreY { get; private set; }
        internal float NetCentreZ { get; private set; }
        internal int Rows { get; private set; }
        internal int Knots { get; private set; }
        /// <summary>The widest and narrowest gap between neighbouring knots of a row, in metres.</summary>
        internal float WidestCell { get; private set; }
        internal float NarrowestCell { get; private set; }
        /// <summary>The largest step between rows along the hull, in metres.</summary>
        internal float RowStep { get; private set; }
        /// <summary>Half length of the ridge the crown ring runs round, in metres; 0 for a single crown.</summary>
        internal float RidgeHalfLength { get; private set; }
        /// <summary>The nearest any rope or knot surface comes to the clear zone's line, in metres; infinite without a clear zone.</summary>
        internal float ClearDistance { get; private set; }

        /// <summary>
        /// Weaves the net round <paramref name="count"/> body points (each coordinate times its scale gives
        /// metres) with rope of <paramref name="ropeRadius"/>, outside <paramref name="clear"/>. A point with a
        /// non-finite coordinate is left out, and so is a non-finite clear zone; no points weave nothing.
        /// </summary>
        internal void Weave(
            float[] xs, float[] ys, float[] zs, int count, float scaleX, float scaleY, float scaleZ, float ropeRadius,
            in ClearZone clear = default)
        {
            VertexCount = 0;
            IndexCount = 0;
            Rows = 0;
            Knots = 0;
            WidestCell = 0f;
            NarrowestCell = 0f;
            RowStep = 0f;
            RidgeHalfLength = 0f;
            NetX = NetY = NetZ = 0f;
            NetCentreX = NetCentreY = NetCentreZ = 0f;
            ClearDistance = float.PositiveInfinity;
            _clearX = clear.X * scaleX;
            _clearZ = clear.Z * scaleZ;
            _clearLow = Math.Min(clear.Y, clear.YEnd) * scaleY;
            _clearHigh = Math.Max(clear.Y, clear.YEnd) * scaleY;
            _clearRadius = NetGunRules.IsFinite(_clearX + _clearZ + _clearLow + _clearHigh + clear.Radius) ? clear.Radius : 0f;
            if (!Hull(xs, ys, zs, count, scaleX, scaleY, scaleZ, ropeRadius * NetGunRules.WrapStandOffShare,
                    out float sole, out float lowest))
                return;

            float knotRadius = ropeRadius * KnotRadiusScale;
            float drop = Sections(sole + NetGunRules.WrapHemMeters, lowest + knotRadius) - NetGunRules.WrapCrownMeters;

            float stretch = Math.Max(1f, drop / (NetGunRules.WrapMaxRows * NetGunRules.WrapRowMeters));
            float step = NetGunRules.WrapRowMeters * stretch, cell = NetGunRules.WrapCellMeters * stretch;
            float closest = cell * NetGunRules.WrapMinCellShare, widest = cell * NetGunRules.WrapMaxCellShare;
            int rows = Math.Max(1, Math.Min(NetGunRules.WrapMaxRows, (int)Math.Ceiling(drop / step)));
            Rows = rows + 1;
            RowStep = step;
            NarrowestCell = float.PositiveInfinity;

            int above = 0;
            for (int j = 0; j <= rows; j++)
            {
                int knots = j == 0 ? CrownRow(cell) : NextRow(j, step, above, closest, widest);
                for (int i = 0; i < knots; i++)
                {
                    ref Knot knot = ref _row[i];
                    bool drawn = !knot.Grounded;
                    for (int t = 0; t < knot.AboveCount; t++)
                    {
                        ref Knot over = ref _above[(knot.AboveFirst + t) % above];
                        if (knot.Grounded && over.Grounded)
                            continue;
                        Tube(over, knot, ropeRadius);
                        drawn = true;
                    }
                    if (drawn)
                    {
                        Sphere(knot.X, knot.Y, knot.Z, knotRadius);
                        Knots++;
                    }
                    ref Knot next = ref _row[(i + 1) % knots];
                    if (knot.Grounded && next.Grounded)
                        continue;
                    float gap = Distance(knot, next);
                    WidestCell = Math.Max(WidestCell, gap);
                    NarrowestCell = Math.Min(NarrowestCell, gap);
                }
                if (j == 0)
                    CrownRope(knots, ropeRadius);
                (_row, _above) = (_above, _row);
                above = knots;
            }

            HemRope(ropeRadius);
            Centre();
        }

        /// <summary>
        /// The hull's support in every direction, in metres, pushed out by <paramref name="pad"/>. Each is the
        /// body's reach along that direction with the outermost <see cref="NetGunRules.WrapLooseShare"/> of its
        /// points left outside, so thin tips poke through and the net holds the bulk, and no less than the
        /// clear zone's reach. Every opposite pair is at
        /// least <see cref="NetGunRules.WrapMinMeters"/> apart. Records the body box; gives the height of the
        /// bulk's underside (<paramref name="sole"/>, where the hem is cut) and of the body's lowest point
        /// (<paramref name="lowest"/>, where the hem lands). False when no point is finite.
        /// </summary>
        private bool Hull(
            float[] xs, float[] ys, float[] zs, int count, float scaleX, float scaleY, float scaleZ, float pad,
            out float sole, out float lowest)
        {
            float[] h = _support, far = _farthest;
            for (int i = 0; i < far.Length; i++)
                far[i] = float.NegativeInfinity;

            int stride = Math.Max(1, (count + MaxHullPoints - 1) / MaxHullPoints);
            int read = 0, kept = 0;
            float minX = float.PositiveInfinity, minY = float.PositiveInfinity, minZ = float.PositiveInfinity;
            float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity, maxZ = float.NegativeInfinity;
            for (int i = 0; i < count; i++)
            {
                float x = xs[i] * scaleX, y = ys[i] * scaleY, z = zs[i] * scaleZ;
                if (!NetGunRules.IsFinite(x + y + z))
                    continue;
                if (x < minX) minX = x; if (x > maxX) maxX = x;
                if (y < minY) minY = y; if (y > maxY) maxY = y;
                if (z < minZ) minZ = z; if (z > maxZ) maxZ = z;
                if (read++ % stride != 0)
                    continue;
                kept++;
                for (int k = 0; k < Directions; k++)
                {
                    // Keeps each direction's Farthest largest reaches, largest first.
                    float d = x * DirX[k] + y * DirY[k] + z * DirZ[k];
                    int first = k * Farthest, at = first + Farthest - 1;
                    if (d <= far[at])
                        continue;
                    for (; at > first && far[at - 1] < d; at--)
                        far[at] = far[at - 1];
                    far[at] = d;
                }
            }
            sole = lowest = minY;
            if (!(maxX >= minX))
                return false;
            int loose = Math.Min(Farthest - 1, (int)(kept * NetGunRules.WrapLooseShare));
            for (int k = 0; k < Directions; k++)
                h[k] = far[k * Farthest + loose];
            sole = -h[Down];
            if (_clearRadius > 0f)
            {
                for (int k = 0; k < Directions; k++)
                {
                    float reach = _clearX * DirX[k] + _clearZ * DirZ[k]
                        + Math.Max(_clearLow * DirY[k], _clearHigh * DirY[k]) + _clearRadius;
                    if (reach > h[k])
                        h[k] = reach;
                }
            }

            BodyX = maxX - minX; BodyY = maxY - minY; BodyZ = maxZ - minZ;
            BodyCentreX = (minX + maxX) / 2f; BodyCentreY = (minY + maxY) / 2f; BodyCentreZ = (minZ + maxZ) / 2f;

            for (int k = 0; k < Directions; k++)
            {
                int opposite = Opposite(k);
                if (opposite < k)
                    continue;
                float grow = (NetGunRules.WrapMinMeters - (h[k] + h[opposite])) / 2f;
                if (grow > 0f)
                {
                    h[k] += grow;
                    h[opposite] += grow;
                    if (k == Up)
                    {
                        sole -= grow;
                        lowest = Math.Min(lowest, sole);
                    }
                }
                h[k] += pad;
                h[opposite] += pad;
            }
            return true;
        }

        private static int Opposite(int k)
        {
            if (k >= Up)
                return k == Up ? Down : Up;
            int ring = k / Azimuths, a = k % Azimuths;
            return (Rings - 1 - ring) * Azimuths + (a + Azimuths / 2) % Azimuths;
        }

        /// <summary>
        /// Cuts the hull's <see cref="Columns"/> sections down to the hem and returns the longest.
        /// The sections fan out evenly from the hull's middle; a body longer than it is wide gets a ridge along
        /// its long axis instead (no shorter than a cell), shortened until its ends sit well inside the hull, with sections straight
        /// across it along its sides and fanned round its ends.
        /// </summary>
        private float Sections(float cut, float ground)
        {
            float[] h = _support;
            float centreX = (h[Right] - h[Left]) / 2f, centreZ = (h[Forward] - h[Back]) / 2f;
            float halfX = (h[Right] + h[Left]) / 2f, halfZ = (h[Forward] + h[Back]) / 2f;
            float axisX = halfZ >= halfX ? 0f : 1f, axisZ = 1f - axisX;
            float half = Math.Min(halfX, halfZ);
            float ridge = Math.Max(halfX, halfZ) - half;
            while (ridge >= NetGunRules.WrapCellMeters
                && !(Chord(centreX + axisX * ridge, centreZ + axisZ * ridge, RidgeMargin * half, out _, out _)
                    && Chord(centreX - axisX * ridge, centreZ - axisZ * ridge, RidgeMargin * half, out _, out _)))
                ridge *= 0.85f;
            if (ridge < NetGunRules.WrapCellMeters)
                ridge = 0f;
            RidgeHalfLength = ridge;

            float fan = (float)Math.PI * half;
            float perimeter = 4f * ridge + 2f * fan;
            float longest = 0f;
            for (int c = 0; c < Columns; c++)
            {
                float u = perimeter * c / Columns;
                float along, side, forward;
                if (u < 2f * ridge)
                {
                    along = u - ridge; side = 1f; forward = 0f;
                }
                else if (u < 2f * ridge + fan)
                {
                    double turn = (u - 2f * ridge) / half;
                    along = ridge; side = (float)Math.Cos(turn); forward = (float)Math.Sin(turn);
                }
                else if (u < 4f * ridge + fan)
                {
                    along = 3f * ridge + fan - u; side = -1f; forward = 0f;
                }
                else
                {
                    double turn = (u - 4f * ridge - fan) / half;
                    along = -ridge; side = -(float)Math.Cos(turn); forward = -(float)Math.Sin(turn);
                }
                float originX = centreX + axisX * along, originZ = centreZ + axisZ * along;
                Chord(originX, originZ, 0f, out float bottom, out float top);
                // Outward: `side` across the ridge (its axis turned a quarter), `forward` along it.
                float outX = axisZ * side + axisX * forward, outZ = -axisX * side + axisZ * forward;
                longest = Math.Max(longest, Section(c, originX, (bottom + top) / 2f, originZ, outX, outZ, cut, ground));
            }
            return longest;
        }

        /// <summary>
        /// The hull's lowest and highest point on the vertical line through (<paramref name="x"/>,
        /// <paramref name="z"/>); false when the line passes within <paramref name="margin"/> of the hull's
        /// sides or misses the hull.
        /// </summary>
        private bool Chord(float x, float z, float margin, out float bottom, out float top)
        {
            float[] h = _support;
            bottom = float.NegativeInfinity;
            top = float.PositiveInfinity;
            for (int k = 0; k < Directions; k++)
            {
                float slack = h[k] - x * DirX[k] - z * DirZ[k];
                float dy = DirY[k];
                if (dy > 1e-4f)
                    top = Math.Min(top, slack / dy);
                else if (dy < -1e-4f)
                    bottom = Math.Max(bottom, slack / dy);
                else if (slack < margin)
                    return false;
            }
            return top > bottom;
        }

        /// <summary>
        /// Cuts hull section <paramref name="c"/>: from the origin inside the hull, rays in the vertical plane
        /// along (<paramref name="outX"/>, <paramref name="outZ"/>) from straight up down to the first that
        /// lands at or below <paramref name="cut"/>. The section ends where it crosses that height, dropped
        /// straight down to <paramref name="ground"/>: the hem. Where the hull under the origin stays above
        /// <paramref name="cut"/> the section ends under the origin instead and the net closes below the body.
        /// Returns the section's length.
        /// </summary>
        private float Section(
            int c, float originX, float originY, float originZ, float outX, float outZ, float cut, float ground)
        {
            float[] h = _support, slack = _slack, outward = _outward;
            for (int k = 0; k < Directions; k++)
            {
                slack[k] = h[k] - (originX * DirX[k] + originY * DirY[k] + originZ * DirZ[k]);
                outward[k] = outX * DirX[k] + outZ * DirZ[k];
            }

            int o = c * ColumnPoints;
            float arc = 0f, lastX = 0f, lastY = 0f, lastZ = 0f;
            int points = 0;
            for (int m = 0; m < ColumnPoints; m++)
            {
                float flat = StepCos[m], rise = StepSin[m];
                float reach = float.PositiveInfinity;
                for (int k = 0; k < Directions; k++)
                {
                    float closing = flat * outward[k] + rise * DirY[k];
                    if (closing > 1e-6f)
                    {
                        float t = slack[k] / closing;
                        if (t < reach)
                            reach = t;
                    }
                }
                float x = originX + reach * flat * outX, y = originY + reach * rise, z = originZ + reach * flat * outZ;
                bool atHem = m > 0 && y <= cut;
                if (atHem)
                {
                    float f = lastY > y ? Math.Max(0f, (lastY - cut) / (lastY - y)) : 0f;
                    x = lastX + (x - lastX) * f;
                    z = lastZ + (z - lastZ) * f;
                    y = ground;
                }
                if (m > 0)
                    arc += Distance(x, y, z, lastX, lastY, lastZ);
                _columnX[o + points] = x; _columnY[o + points] = y; _columnZ[o + points] = z;
                _columnArc[o + points] = arc;
                points++;
                if (atHem)
                    break;
                lastX = x; lastY = y; lastZ = z;
            }
            _columnCount[c] = points;
            return arc;
        }

        /// <summary>
        /// Lays row <paramref name="j"/> across the sections: on each the point
        /// <see cref="NetGunRules.WrapCrownMeters"/> (a quarter of a shorter section) and <paramref name="j"/>
        /// steps down from its top, or its hem once it has run out, and measures the row's length up to each
        /// section.
        /// </summary>
        private void LayRow(int j, float step)
        {
            for (int c = 0; c < Columns; c++)
            {
                int o = c * ColumnPoints, points = _columnCount[c];
                float length = _columnArc[o + points - 1];
                float at = Math.Min(NetGunRules.WrapCrownMeters, length / 4f) + j * step;
                _rowGrounded[c] = at >= length;
                if (at > length)
                    at = length;
                int m = 1;
                while (m < points - 1 && _columnArc[o + m] < at)
                    m++;
                float from = _columnArc[o + m - 1], to = _columnArc[o + m];
                float f = to > from ? Math.Max(0f, Math.Min(1f, (at - from) / (to - from))) : 0f;
                _rowX[c] = _columnX[o + m - 1] + (_columnX[o + m] - _columnX[o + m - 1]) * f;
                _rowY[c] = _columnY[o + m - 1] + (_columnY[o + m] - _columnY[o + m - 1]) * f;
                _rowZ[c] = _columnZ[o + m - 1] + (_columnZ[o + m] - _columnZ[o + m - 1]) * f;
            }

            float arc = 0f;
            for (int c = 0; c < Columns; c++)
            {
                _rowArc[c] = arc;
                int next = (c + 1) % Columns;
                arc += Distance(_rowX[c], _rowY[c], _rowZ[c], _rowX[next], _rowY[next], _rowZ[next]);
            }
            _rowLength = arc;
        }

        /// <summary>Puts <paramref name="knot"/> on the laid row at section coordinate <paramref name="column"/> (any value; it wraps).</summary>
        private void Place(ref Knot knot, float column)
        {
            column -= (float)Math.Floor(column / Columns) * Columns;
            int c = Math.Min(Columns - 1, (int)column), next = (c + 1) % Columns;
            float f = column - c;
            knot.Column = column;
            knot.X = _rowX[c] + (_rowX[next] - _rowX[c]) * f;
            knot.Y = _rowY[c] + (_rowY[next] - _rowY[c]) * f;
            knot.Z = _rowZ[c] + (_rowZ[next] - _rowZ[c]) * f;
            knot.Grounded = _rowGrounded[c] && _rowGrounded[next];
        }

        /// <summary>
        /// The section coordinate <paramref name="share"/> of the way along the laid row from section
        /// coordinate <paramref name="from"/> round to <paramref name="to"/>, measured in metres.
        /// </summary>
        private float Between(float from, float to, float share)
        {
            float start = ArcAt(from), gap = ArcAt(to) - start;
            if (gap < 0f)
                gap += _rowLength;
            return ColumnAt(start + gap * share);
        }

        /// <summary>The laid row's length from section 0 to section coordinate <paramref name="column"/>.</summary>
        private float ArcAt(float column)
        {
            int c = Math.Min(Columns - 1, (int)column);
            float next = c == Columns - 1 ? _rowLength : _rowArc[c + 1];
            return _rowArc[c] + (next - _rowArc[c]) * (column - c);
        }

        /// <summary>The section coordinate <paramref name="arc"/> metres along the laid row (any value; it wraps).</summary>
        private float ColumnAt(float arc)
        {
            if (_rowLength > 0f)
                arc -= (float)Math.Floor(arc / _rowLength) * _rowLength;
            int lo = 0, hi = Columns - 1;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (_rowArc[mid] <= arc)
                    lo = mid;
                else
                    hi = mid - 1;
            }
            float span = (lo == Columns - 1 ? _rowLength : _rowArc[lo + 1]) - _rowArc[lo];
            return lo + (span > 0f ? Math.Max(0f, Math.Min(1f, (arc - _rowArc[lo]) / span)) : 0f);
        }

        /// <summary>The crown row: knots evenly along its length, one per <paramref name="cell"/>, at least 3. Returns their count.</summary>
        private int CrownRow(float cell)
        {
            LayRow(0, 0f);
            int knots = Math.Max(3, (int)Math.Round(_rowLength / cell));
            Grow(knots);
            for (int i = 0; i < knots; i++)
            {
                _row[i].AboveFirst = 0;
                _row[i].AboveCount = 0;
                Place(ref _row[i], ColumnAt(_rowLength * i / knots));
            }
            return knots;
        }

        /// <summary>
        /// Row <paramref name="j"/> under the <paramref name="above"/> knots of the row over it: a knot under
        /// the middle of each gap, roped to the gap's two knots. A knot closer than <paramref name="closest"/>
        /// to the one before it joins it (the joined knot takes every rope of both), down to 3 knots; a gap
        /// over <paramref name="widest"/> gets evenly spaced knots, each roped to the one knot over the gap.
        /// Two knots on the hem are neither joined nor added between. Returns the row's knot count.
        /// </summary>
        private int NextRow(int j, float step, int above, float closest, float widest)
        {
            LayRow(j, step);
            Grow(above);
            int knots = 0, joined = 0;
            for (int i = 0; i < above; i++)
            {
                float column = Between(_above[i].Column, _above[(i + 1) % above].Column, 0.5f);
                ref Knot knot = ref _row[knots];
                Place(ref knot, column);
                knot.AboveFirst = i;
                knot.AboveCount = 2;
                if (knots > 0 && above - joined > 3 && TooClose(knot, _row[knots - 1], closest))
                {
                    ref Knot before = ref _row[knots - 1];
                    before.AboveCount++;
                    Place(ref before, Between(before.Column, column, 0.5f));
                    joined++;
                }
                else
                {
                    knots++;
                }
            }
            if (knots > 3 && TooClose(_row[knots - 1], _row[0], closest))
            {
                ref Knot last = ref _row[knots - 1];
                ref Knot first = ref _row[0];
                first.AboveFirst = last.AboveFirst;
                first.AboveCount += last.AboveCount - 1;
                Place(ref first, Between(last.Column, first.Column, 0.5f));
                knots--;
            }

            int total = knots;
            for (int i = 0; i < knots; i++)
                total += Added(_row[i], _row[(i + 1) % knots], widest);
            if (total == knots)
                return knots;
            Grow(total);
            int count = 0;
            for (int i = 0; i < knots; i++)
            {
                _spare[count++] = _row[i];
                ref Knot next = ref _row[(i + 1) % knots];
                int added = Added(_row[i], next, widest);
                for (int a = 1; a <= added; a++)
                {
                    ref Knot knot = ref _spare[count++];
                    Place(ref knot, Between(_row[i].Column, next.Column, a / (added + 1f)));
                    knot.AboveFirst = next.AboveFirst;
                    knot.AboveCount = 1;
                }
            }
            (_row, _spare) = (_spare, _row);
            return count;
        }

        private static bool TooClose(in Knot a, in Knot b, float closest) =>
            !(a.Grounded && b.Grounded) && Distance(a, b) < closest;

        /// <summary>Knots to add between two neighbours of a row: none on the hem, else one per <paramref name="widest"/> of their gap.</summary>
        private static int Added(in Knot a, in Knot b, float widest) =>
            a.Grounded && b.Grounded ? 0 : (int)(Distance(a, b) / widest);

        private void Grow(int knots)
        {
            if (knots <= _row.Length)
                return;
            int length = Math.Max(knots, _row.Length * 2);
            Array.Resize(ref _row, length);
            Array.Resize(ref _above, length);
            Array.Resize(ref _spare, length);
        }

        /// <summary>The rope closing the crown row, through its knots and the row point midway between each pair.</summary>
        private void CrownRope(int knots, float radius)
        {
            var mid = new Knot();
            for (int i = 0; i < knots; i++)
            {
                ref Knot next = ref _row[(i + 1) % knots];
                Place(ref mid, Between(_row[i].Column, next.Column, 0.5f));
                Tube(_row[i], mid, radius);
                Tube(mid, next, radius);
            }
        }

        /// <summary>The rope round the hem, from each section's foot to the next.</summary>
        private void HemRope(float radius)
        {
            for (int c = 0; c < Columns; c++)
            {
                int a = c * ColumnPoints + _columnCount[c] - 1;
                int next = (c + 1) % Columns, b = next * ColumnPoints + _columnCount[next] - 1;
                Tube(_columnX[a], _columnY[a], _columnZ[a], _columnX[b], _columnY[b], _columnZ[b], radius);
            }
        }

        private void Tube(in Knot a, in Knot b, float radius) => Tube(a.X, a.Y, a.Z, b.X, b.Y, b.Z, radius);

        /// <summary>A four-sided rope between two points, its faces outward; nothing for a rope under 0.1 mm long.</summary>
        private void Tube(float ax, float ay, float az, float bx, float by, float bz, float radius)
        {
            float tx = bx - ax, ty = by - ay, tz = bz - az;
            float length = (float)Math.Sqrt(tx * tx + ty * ty + tz * tz);
            if (!(length > 1e-4f))
                return;
            tx /= length; ty /= length; tz /= length;

            // n = t x the axis t leans on least, s = t x n.
            float nx, ny, nz;
            float absX = Math.Abs(tx), absY = Math.Abs(ty), absZ = Math.Abs(tz);
            if (absX <= absY && absX <= absZ) { nx = 0f; ny = tz; nz = -ty; }
            else if (absY <= absZ) { nx = -tz; ny = 0f; nz = tx; }
            else { nx = ty; ny = -tx; nz = 0f; }
            float n = (float)Math.Sqrt(nx * nx + ny * ny + nz * nz);
            nx /= n; ny /= n; nz /= n;
            float sx = ty * nz - tz * ny, sy = tz * nx - tx * nz, sz = tx * ny - ty * nx;

            Reserve(8, 24);
            int first = VertexCount;
            for (int end = 0; end < 2; end++)
            {
                float px = end == 0 ? ax : bx, py = end == 0 ? ay : by, pz = end == 0 ? az : bz;
                for (int i = 0; i < 4; i++)
                {
                    // Corner i sits a quarter turn on from corner i - 1, from n toward s; its tangent runs on round.
                    float onN = (i & 1) == 0 ? (i == 2 ? -1f : 1f) : 0f;
                    float onS = (i & 1) == 1 ? (i == 3 ? -1f : 1f) : 0f;
                    float rx = nx * onN + sx * onS, ry = ny * onN + sy * onS, rz = nz * onN + sz * onS;
                    // The rope texture runs out over corners 0 to 2 and back to corner 0 through corner 3.
                    Vertex(px + rx * radius, py + ry * radius, pz + rz * radius, rx, ry, rz,
                        sx * onN - nx * onS, sy * onN - ny * onS, sz * onN - nz * onS,
                        RopeUvLeft + RopeUvSide * (i == 3 ? 1 : i), end * length * RopeUvPerMeter);
                }
            }
            for (int i = 0; i < 4; i++)
            {
                int v = first + i, next = first + (i + 1) % 4;
                Triangle(v, next, next + 4);
                Triangle(v, next + 4, v + 4);
            }
        }

        /// <summary>An eight-faced knot of <paramref name="radius"/> at a point.</summary>
        private void Sphere(float x, float y, float z, float radius)
        {
            Reserve(6, 24);
            int first = VertexCount;
            float u = RopeUvLeft + RopeUvSide * 2f, v = radius * RopeUvPerMeter;
            Vertex(x + radius, y, z, 1f, 0f, 0f, 0f, 0f, 1f, u, 0f);
            Vertex(x - radius, y, z, -1f, 0f, 0f, 0f, 0f, -1f, u, 0f);
            Vertex(x, y + radius, z, 0f, 1f, 0f, 1f, 0f, 0f, u, v);
            Vertex(x, y - radius, z, 0f, -1f, 0f, 1f, 0f, 0f, u, v);
            Vertex(x, y, z + radius, 0f, 0f, 1f, -1f, 0f, 0f, u, 0f);
            Vertex(x, y, z - radius, 0f, 0f, -1f, 1f, 0f, 0f, u, 0f);
            for (int corner = 0; corner < 8; corner++)
            {
                int onX = first + (corner & 1), onY = first + 2 + ((corner >> 1) & 1), onZ = first + 4 + ((corner >> 2) & 1);
                bool mirrored = ((corner & 1) + ((corner >> 1) & 1) + ((corner >> 2) & 1)) % 2 == 1;
                if (mirrored)
                    Triangle(onX, onZ, onY);
                else
                    Triangle(onX, onY, onZ);
            }
        }

        private void Reserve(int vertices, int indices)
        {
            int needed = (VertexCount + vertices) * VertexFloats;
            if (needed > _vertices.Length)
                Array.Resize(ref _vertices, Math.Max(needed, _vertices.Length * 2));
            if (IndexCount + indices > _triangles.Length)
                Array.Resize(ref _triangles, Math.Max(IndexCount + indices, _triangles.Length * 2));
        }

        private void Vertex(
            float x, float y, float z, float nx, float ny, float nz, float tx, float ty, float tz, float u, float v)
        {
            int o = VertexCount++ * VertexFloats;
            float[] vertices = _vertices;
            vertices[o] = x; vertices[o + 1] = y; vertices[o + 2] = z;
            vertices[o + 3] = nx; vertices[o + 4] = ny; vertices[o + 5] = nz;
            vertices[o + 6] = tx; vertices[o + 7] = ty; vertices[o + 8] = tz; vertices[o + 9] = 1f;
            vertices[o + 10] = u; vertices[o + 11] = v;
        }

        private void Triangle(int a, int b, int c)
        {
            _triangles[IndexCount++] = a;
            _triangles[IndexCount++] = b;
            _triangles[IndexCount++] = c;
        }

        /// <summary>
        /// Moves every vertex so the body box's centre is the origin and records the net's box and how near it
        /// comes to the clear zone's line.
        /// </summary>
        private void Centre()
        {
            float minX = float.PositiveInfinity, minY = float.PositiveInfinity, minZ = float.PositiveInfinity;
            float maxX = float.NegativeInfinity, maxY = float.NegativeInfinity, maxZ = float.NegativeInfinity;
            float[] vertices = _vertices;
            for (int i = 0; i < VertexCount; i++)
            {
                int o = i * VertexFloats;
                float x = vertices[o], y = vertices[o + 1], z = vertices[o + 2];
                if (_clearRadius > 0f)
                {
                    float beside = y < _clearLow ? _clearLow - y : y > _clearHigh ? y - _clearHigh : 0f;
                    ClearDistance = Math.Min(ClearDistance, Distance(x, beside, z, _clearX, 0f, _clearZ));
                }
                if (x < minX) minX = x; if (x > maxX) maxX = x;
                if (y < minY) minY = y; if (y > maxY) maxY = y;
                if (z < minZ) minZ = z; if (z > maxZ) maxZ = z;
                vertices[o] = x - BodyCentreX;
                vertices[o + 1] = y - BodyCentreY;
                vertices[o + 2] = z - BodyCentreZ;
            }
            if (VertexCount == 0)
                return;
            NetX = maxX - minX;
            NetY = maxY - minY;
            NetZ = maxZ - minZ;
            NetCentreX = (minX + maxX) / 2f - BodyCentreX;
            NetCentreY = (minY + maxY) / 2f - BodyCentreY;
            NetCentreZ = (minZ + maxZ) / 2f - BodyCentreZ;
        }

        private static float Distance(in Knot a, in Knot b) => Distance(a.X, a.Y, a.Z, b.X, b.Y, b.Z);

        private static float Distance(float ax, float ay, float az, float bx, float by, float bz)
        {
            float dx = ax - bx, dy = ay - by, dz = az - bz;
            return (float)Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }
    }
}
