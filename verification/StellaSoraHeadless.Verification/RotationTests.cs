using TrueSync;
using Xunit;

namespace StellaSoraHeadless.Verification;

public sealed class RotationTests
{
    [Fact]
    public void VectorRotationUsesDegreesLikeCombatComboAngles()
    {
        var result = TSVector2.Rotate(TSVector2.up, (FP)90);
        Assert.True(FP.Abs(result.x + FP.One) < FP.EN3);
        Assert.True(FP.Abs(result.y) < FP.EN3);
    }

    [Fact]
    public void RotateTowardsStillUsesDegrees()
    {
        var result = TSVector2.up.RotateTowards(TSVector2.left, (FP)90);
        Assert.True(FP.Abs(result.x + FP.One) < FP.EN3);
        Assert.True(FP.Abs(result.y) < FP.EN3);
    }

    [Theory]
    [InlineData(0f, 1f)]
    [InlineData(1f, 1f)]
    [InlineData(1f, 0f)]
    [InlineData(1f, -1f)]
    [InlineData(0f, -1f)]
    [InlineData(-1f, -1f)]
    [InlineData(-1f, 0f)]
    [InlineData(-1f, 1f)]
    [InlineData(-0.94f, 0.34f)]
    [InlineData(0.34f, -0.94f)]
    public void LookRotationEulerAnglesMatchesActorMovementFsmForward(float dx, float dy)
    {
        var dir = new TSVector2((FP)dx, (FP)dy).normalized;
        var q = TSQuaternion.LookRotation(new TSVector(dir.x, FP.Zero, dir.y), TSVector.up);
        var euler = q.eulerAngles;
        FP rot = euler.x >= FP.Zero ? -euler.y : euler.y + (FP)180;
        var recovered = TSVector2.Rotate(TSVector2.up, rot);

        Assert.True(FP.Abs(recovered.x - dir.x) < (FP)0.01f, $"dir=({dir.x}, {dir.y}) euler=({euler.x}, {euler.y}, {euler.z}) rot={rot} recovered=({recovered.x}, {recovered.y})");
        Assert.True(FP.Abs(recovered.y - dir.y) < (FP)0.01f, $"dir=({dir.x}, {dir.y}) euler=({euler.x}, {euler.y}, {euler.z}) rot={rot} recovered=({recovered.x}, {recovered.y})");
    }

    [Fact]
    public void RotateTowardsEulerAnglesStepsTowardTargetWithoutMirroring()
    {
        var from = TSQuaternion.LookRotation(new TSVector(FP.Zero, FP.Zero, FP.One), TSVector.up);
        var targetDir = new TSVector2(-FP.One, FP.One).normalized;
        var to = TSQuaternion.LookRotation(new TSVector(targetDir.x, FP.Zero, targetDir.y), TSVector.up);
        var euler = TSQuaternion.RotateTowards(from, to, (FP)30).eulerAngles;
        FP rot = euler.x >= FP.Zero ? -euler.y : euler.y + (FP)180;
        var recovered = TSVector2.Rotate(TSVector2.up, rot);
        var expected = TSVector2.Rotate(TSVector2.up, (FP)30);

        Assert.True(recovered.x < FP.Zero, $"Expected West (x < 0), got ({recovered.x}, {recovered.y})");
        Assert.True(FP.Abs(recovered.x - expected.x) < (FP)0.01f, $"Expected ({expected.x}, {expected.y}), got ({recovered.x}, {recovered.y})");
        Assert.True(FP.Abs(recovered.y - expected.y) < (FP)0.01f, $"Expected ({expected.x}, {expected.y}), got ({recovered.x}, {recovered.y})");
    }
}
