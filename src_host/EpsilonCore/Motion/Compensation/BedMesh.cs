using EpsilonCore.Motion.Kinematics;
using GenericHelpers;
using System.Collections.Immutable;
using UnitsNet;

namespace EpsilonCore.Motion.Compensation;

/// <summary>
/// Mesh bed leveling: a grid of bed heights over X and Y, interpolated bicubically (Catmull-Rom, clamped at the edges
/// and outside the grid), added to Z. Physical Z = logical Z + height(X, Y) × fade(Z), where fade is 1 at and below
/// Z = 0, falls linearly to 0 at <see cref="FadeHeight"/> and stays 0 above it (1 everywhere without a fade height).
/// X and Y are unchanged. Set with <see cref="Commands.SetupCommands.SetBedMeshCommand"/>; immutable.
/// </summary>
public sealed class BedMesh : ICompensation
{
    /// <summary>
    /// The heights in meters, row by row along Y, each row along X.
    /// </summary>
    private readonly double[] heights;

    /// <summary>
    /// Makes a mesh from already checked values.
    /// </summary>
    /// <param name="axisIdX">The X axis's id.</param>
    /// <param name="axisIdY">The Y axis's id.</param>
    /// <param name="axisIdZ">The Z axis's id.</param>
    /// <param name="minX">X of the first column.</param>
    /// <param name="maxX">X of the last column.</param>
    /// <param name="minY">Y of the first row.</param>
    /// <param name="maxY">Y of the last row.</param>
    /// <param name="countX">Points per row.</param>
    /// <param name="countY">Rows.</param>
    /// <param name="heights">The heights in meters, row by row.</param>
    /// <param name="fadeHeight">The fade height, or null for no fade.</param>
    private BedMesh(uint axisIdX, uint axisIdY, uint axisIdZ, Length minX, Length maxX, Length minY, Length maxY,
        int countX, int countY, double[] heights, Length? fadeHeight)
    {
        AxisIdX = axisIdX;
        AxisIdY = axisIdY;
        AxisIdZ = axisIdZ;
        MinX = minX;
        MaxX = maxX;
        MinY = minY;
        MaxY = maxY;
        CountX = countX;
        CountY = countY;
        this.heights = heights;
        FadeHeight = fadeHeight;
    }

    /// <inheritdoc />
    public string Name => "Bed mesh";

    /// <summary>
    /// The id of the X axis (<see cref="Axis.AxisLinear"/>) the mesh is laid out along.
    /// </summary>
    public uint AxisIdX { get; }

    /// <summary>
    /// The id of the Y axis the mesh is laid out along.
    /// </summary>
    public uint AxisIdY { get; }

    /// <summary>
    /// The id of the Z axis the mesh corrects.
    /// </summary>
    public uint AxisIdZ { get; }

    /// <summary>
    /// X of the first column of points.
    /// </summary>
    public Length MinX { get; }

    /// <summary>
    /// X of the last column of points.
    /// </summary>
    public Length MaxX { get; }

    /// <summary>
    /// Y of the first row of points.
    /// </summary>
    public Length MinY { get; }

    /// <summary>
    /// Y of the last row of points.
    /// </summary>
    public Length MaxY { get; }

    /// <summary>
    /// Points per row (along X). At least 2.
    /// </summary>
    public int CountX { get; }

    /// <summary>
    /// Rows (along Y). At least 2.
    /// </summary>
    public int CountY { get; }

    /// <summary>
    /// The logical Z at and above which the mesh no longer corrects Z, or null to correct at every height. Every
    /// height is below it, so the correction stays invertible.
    /// </summary>
    public Length? FadeHeight { get; }

    /// <summary>
    /// Makes a mesh, checking its values.
    /// </summary>
    /// <param name="axisIdX">The X axis's id.</param>
    /// <param name="axisIdY">The Y axis's id.</param>
    /// <param name="axisIdZ">The Z axis's id.</param>
    /// <param name="minX">X of the first column.</param>
    /// <param name="maxX">X of the last column; more than <paramref name="minX"/>.</param>
    /// <param name="minY">Y of the first row.</param>
    /// <param name="maxY">Y of the last row; more than <paramref name="minY"/>.</param>
    /// <param name="heights">The bed's height at each point (where Z = 0 really is), row by row along Y, each row
    /// along X: at least 2 rows of at least 2 points, all rows the same length.</param>
    /// <param name="fadeHeight">The fade height (positive and above every height), or null for no fade.</param>
    /// <returns>The mesh, or an <see cref="ArgumentException"/> describing what is wrong.</returns>
    public static Result<BedMesh> Create(uint axisIdX, uint axisIdY, uint axisIdZ, Length minX, Length maxX,
        Length minY, Length maxY, IReadOnlyList<IReadOnlyList<Length>> heights, Length? fadeHeight = null)
    {
        if (axisIdX == axisIdY || axisIdX == axisIdZ || axisIdY == axisIdZ)
            return new ArgumentException("A bed mesh needs three different axes.");
        if (!(maxX > minX) || !(maxY > minY))
            return new ArgumentException("A bed mesh's maximum X and Y must be more than its minimum ones.");
        if (heights.Count < 2 || heights[0].Count < 2)
            return new ArgumentException("A bed mesh needs at least 2 rows of at least 2 points.");

        int countX = heights[0].Count;
        if (heights.Any(row => row.Count != countX))
            return new ArgumentException("Every row of a bed mesh must have the same number of points.");

        double[] values = [.. heights.SelectMany(row => row.Select(height => height.Meters))];
        if (values.Any(value => !double.IsFinite(value)))
            return new ArgumentException("A bed mesh's heights must be finite.");
        if (fadeHeight is Length fade && (!(fade.Meters > 0) || values.Any(value => value >= fade.Meters)))
            return new ArgumentException("A bed mesh's fade height must be positive and above every height.");

        return new BedMesh(axisIdX, axisIdY, axisIdZ, minX, maxX, minY, maxY, countX, heights.Count, values, fadeHeight);
    }

    /// <summary>
    /// The height of one point of the grid.
    /// </summary>
    /// <param name="column">Its column, from 0 to <see cref="CountX"/> - 1.</param>
    /// <param name="row">Its row, from 0 to <see cref="CountY"/> - 1.</param>
    /// <returns>The height.</returns>
    /// <exception cref="IndexOutOfRangeException">The column or row is outside the grid.</exception>
    public Length Height(int column, int row) => Length.FromMeters(heights[(row * CountX) + column]);

    /// <summary>
    /// The bed's height at a point, interpolated bicubically; X and Y outside the grid are clamped to its edge.
    /// </summary>
    /// <param name="x">X.</param>
    /// <param name="y">Y.</param>
    /// <returns>The height.</returns>
    public Length HeightAt(Length x, Length y) => Length.FromMeters(HeightAtMeters(x.Meters, y.Meters));

    /// <inheritdoc />
    public Result ToPhysical(CompositeKinematicSystem system, Span<Length?> linear, Span<Angle?> rotational)
    {
        Result<(int X, int Y, int Z)> indices = Indices(system);
        if (indices.IsError)
            return indices.Exception;
        (int ix, int iy, int iz) = indices.Value;
        if (linear[iz] is not Length z)
            return Result.Success;
        if (linear[ix] is not Length x || linear[iy] is not Length y)
        {
            linear[iz] = null;
            return Result.Success;
        }

        double height = HeightAtMeters(x.Meters, y.Meters);
        linear[iz] = Length.FromMeters(z.Meters + (height * Fade(z.Meters)));
        return Result.Success;
    }

    /// <inheritdoc />
    public Result ToLogical(CompositeKinematicSystem system, Span<Length?> linear, Span<Angle?> rotational)
    {
        Result<(int X, int Y, int Z)> indices = Indices(system);
        if (indices.IsError)
            return indices.Exception;
        (int ix, int iy, int iz) = indices.Value;
        if (linear[iz] is not Length z)
            return Result.Success;
        if (linear[ix] is not Length x || linear[iy] is not Length y)
        {
            linear[iz] = null;
            return Result.Success;
        }

        double height = HeightAtMeters(x.Meters, y.Meters);
        double physical = z.Meters;
        double logical;
        if (FadeHeight is not Length fade || physical <= height)
            logical = physical - height;            // below Z = 0, or no fade: full correction
        else if (physical >= fade.Meters)
            logical = physical;                     // above the fade height: no correction
        else
            logical = (physical - height) / (1 - (height / fade.Meters));
        linear[iz] = Length.FromMeters(logical);
        return Result.Success;
    }

    /// <summary>
    /// The bed's height at a point in meters, by Catmull-Rom interpolation over the 4 × 4 points around it (edge points
    /// repeated past the edges).
    /// </summary>
    /// <param name="x">X in meters.</param>
    /// <param name="y">Y in meters.</param>
    /// <returns>The height in meters.</returns>
    private double HeightAtMeters(double x, double y)
    {
        (int column, double tx) = Cell(x, MinX.Meters, MaxX.Meters, CountX);
        (int row, double ty) = Cell(y, MinY.Meters, MaxY.Meters, CountY);
        Span<double> wx = stackalloc double[4];
        Span<double> wy = stackalloc double[4];
        Weights(tx, wx);
        Weights(ty, wy);

        double height = 0;
        for (int j = 0; j < 4; j++)
        {
            int r = Math.Clamp(row - 1 + j, 0, CountY - 1);
            for (int i = 0; i < 4; i++)
            {
                int c = Math.Clamp(column - 1 + i, 0, CountX - 1);
                height += wx[i] * wy[j] * heights[(r * CountX) + c];
            }
        }
        return height;
    }

    /// <summary>
    /// Which cell of a grid line a coordinate falls in, and where in it.
    /// </summary>
    /// <param name="value">The coordinate.</param>
    /// <param name="min">The first point's coordinate.</param>
    /// <param name="max">The last point's coordinate.</param>
    /// <param name="count">The number of points.</param>
    /// <returns>The index of the cell's first point (0 to <paramref name="count"/> - 2) and the fraction of the way to
    /// the next point (0 to 1), clamped to the grid.</returns>
    private static (int Index, double Fraction) Cell(double value, double min, double max, int count)
    {
        double position = Math.Clamp((value - min) / (max - min) * (count - 1), 0, count - 1);
        int index = Math.Min((int)Math.Floor(position), count - 2);
        return (index, position - index);
    }

    /// <summary>
    /// The Catmull-Rom weights of the four points around a fraction t of the way between the middle two.
    /// </summary>
    /// <param name="t">The fraction, from 0 to 1.</param>
    /// <param name="weights">Receives the four weights, which add up to 1.</param>
    private static void Weights(double t, Span<double> weights)
    {
        double t2 = t * t;
        double t3 = t2 * t;
        weights[0] = 0.5 * (-t + (2 * t2) - t3);
        weights[1] = 0.5 * (2 - (5 * t2) + (3 * t3));
        weights[2] = 0.5 * (t + (4 * t2) - (3 * t3));
        weights[3] = 0.5 * (-t2 + t3);
    }

    /// <summary>
    /// How much of the correction applies at a logical Z.
    /// </summary>
    /// <param name="z">Logical Z in meters.</param>
    /// <returns>1 at and below 0, falling linearly to 0 at <see cref="FadeHeight"/>; always 1 without a fade height.</returns>
    private double Fade(double z) =>
        FadeHeight is Length fade ? Math.Clamp(1 - (z / fade.Meters), 0, 1) : 1;

    /// <summary>
    /// Finds the mesh's axes among the system's linear axes.
    /// </summary>
    /// <param name="system">The kinematic system.</param>
    /// <returns>The indices of X, Y and Z, or an error if the system doesn't have one of them.</returns>
    private Result<(int X, int Y, int Z)> Indices(CompositeKinematicSystem system)
    {
        int x = system.AxisIdsLinear.IndexOf(AxisIdX);
        int y = system.AxisIdsLinear.IndexOf(AxisIdY);
        int z = system.AxisIdsLinear.IndexOf(AxisIdZ);
        if (x < 0 || y < 0 || z < 0)
            return new InvalidOperationException("The bed mesh's axes aren't all in the kinematics.");
        return (x, y, z);
    }
}
