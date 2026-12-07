using EpsilonCore.Machines;
using EpsilonCore.Motion;
using GenericHelpers;
using UnitsNet;

namespace EpsilonCore.Tests.Motion;

/// <summary>
/// Tests for <see cref="Move.New"/>.
/// </summary>
public class MoveTests
{
    /// <summary>
    /// Tolerance for positions along the path.
    /// </summary>
    private const double TOLERANCE_MM = 1e-9;

    /// <summary>
    /// A move's points must run from its start to its target. Regression test: points used to be spaced at
    /// i / pointCount, so the last point stopped one segment short of the target.
    /// </summary>
    [Theory]
    [InlineData(40, 10, 20, 40)]
    [InlineData(40, 10, 40.05, 10)]
    [InlineData(40, 10, 40.1, 10)]
    [InlineData(-20, 30, 30, -20)]
    public void PointsRunFromStartToTarget(double startX, double startY, double endX, double endY)
    {
        Move move = NewMove(startX, startY, endX, endY);

        MovePoint first = move.Points[0];
        MovePoint last = move.Points[^1];
        Assert.Equal(0, first.PathRatio);
        Assert.Equal(1, last.PathRatio);
        Assert.Equal(startX, first.AxisPositionsLinear[0]!.Value.Millimeters, TOLERANCE_MM);
        Assert.Equal(startY, first.AxisPositionsLinear[1]!.Value.Millimeters, TOLERANCE_MM);
        Assert.Equal(endX, last.AxisPositionsLinear[0]!.Value.Millimeters, TOLERANCE_MM);
        Assert.Equal(endY, last.AxisPositionsLinear[1]!.Value.Millimeters, TOLERANCE_MM);
    }

    /// <summary>
    /// Points are evenly spaced along the path, at most 0.1 mm apart.
    /// </summary>
    [Fact]
    public void PointsAreEvenlySpaced()
    {
        Move move = NewMove(40, 10, 20, 40);
        int segmentCount = move.Points.Count - 1;
        double expectedStep = 1.0 / segmentCount;

        for (int i = 1; i < move.Points.Count; i++)
            Assert.Equal(expectedStep, move.Points[i].PathRatio - move.Points[i - 1].PathRatio, 1e-12);

        Assert.True(move.AxisHypotenuseDistanceLinear.Millimeters / segmentCount <= 0.1 + TOLERANCE_MM);
    }

    /// <summary>
    /// A move with no distance is refused.
    /// </summary>
    [Fact]
    public void ZeroDistanceIsRefused()
    {
        Result<Move> move = TryNewMove(40, 10, 40, 10);
        Assert.True(move.IsError);
    }

    /// <summary>
    /// A move outside an axis's travel limits is refused.
    /// </summary>
    [Fact]
    public void OutOfRangeIsRefused()
    {
        Result<Move> move = TryNewMove(40, 10, 70, 10);
        Assert.True(move.IsError);
    }

    /// <summary>
    /// Creates a move on the test SCARA machine and fails the test if it is refused.
    /// </summary>
    /// <param name="startX">Starting X in mm.</param>
    /// <param name="startY">Starting Y in mm.</param>
    /// <param name="endX">Target X in mm.</param>
    /// <param name="endY">Target Y in mm.</param>
    /// <returns>The move.</returns>
    private static Move NewMove(double startX, double startY, double endX, double endY)
    {
        Result<Move> move = TryNewMove(startX, startY, endX, endY);
        Assert.True(move.IsSuccess, move.IsError ? move.Exception.Message : null);
        return move.Value;
    }

    /// <summary>
    /// Creates a move on the test SCARA machine at 50 mm/s.
    /// </summary>
    /// <param name="startX">Starting X in mm.</param>
    /// <param name="startY">Starting Y in mm.</param>
    /// <param name="endX">Target X in mm.</param>
    /// <param name="endY">Target Y in mm.</param>
    /// <returns>The move, or why it was refused.</returns>
    private static Result<Move> TryNewMove(double startX, double startY, double endX, double endY)
    {
        MachineStatePredicted machine = TestMachines.Scara(startX, startY);
        return Move.New(
            machine.MotionSystem.Precisions,
            machine.MotionSystem.CompositeKinematicSystem,
            machine.Entities,
            [Length.FromMillimeters(startX), Length.FromMillimeters(startY)],
            [],
            [Length.FromMillimeters(endX), Length.FromMillimeters(endY)],
            [],
            Speed.FromMillimetersPerSecond(50),
            null);
    }
}
