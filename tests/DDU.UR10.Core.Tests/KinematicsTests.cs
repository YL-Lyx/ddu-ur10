using DDU.UR10.Core.Kinematics;
using DDU.UR10.TestKit;

namespace DDU.UR10.Core.Tests;

public static class KinematicsTests
{
    const double Tol = 1e-9;

    [Test]
    public static void ZeroPoseFlangePosition()
    {
        // At all-zero joints the UR10 flange is at (a2 + a3, -(d4 + d6), d1 - d5).
        var p = UR10Kinematics.Forward([0, 0, 0, 0, 0, 0]);
        Assert.Near(-1.1843, p.X, Tol, "x");
        Assert.Near(-0.256141, p.Y, Tol, "y");
        Assert.Near(0.0116, p.Z, Tol, "z");
    }

    [Test]
    public static void ZeroPoseFlangeRotationIsRx90()
    {
        var p = UR10Kinematics.Forward([0, 0, 0, 0, 0, 0]);
        double[] ur = p.ToUrPose();
        Assert.Near(Math.PI / 2, ur[3], Tol, "rx");
        Assert.Near(0, ur[4], Tol, "ry");
        Assert.Near(0, ur[5], Tol, "rz");
    }

    [Test]
    public static void BaseJointRotatesAboutZ()
    {
        var p0 = UR10Kinematics.Forward([0, 0, 0, 0, 0, 0]);
        var p1 = UR10Kinematics.Forward([Math.PI / 2, 0, 0, 0, 0, 0]);
        Assert.Near(-p0.Y, p1.X, Tol, "x");
        Assert.Near(p0.X, p1.Y, Tol, "y");
        Assert.Near(p0.Z, p1.Z, Tol, "z");
    }

    [Test]
    public static void ForwardAllEndsAtFlange()
    {
        double[] q = [0.3, -1.2, 1.4, -0.5, 1.1, -2.0];
        var all = UR10Kinematics.ForwardAll(q);
        var flange = UR10Kinematics.Forward(q);
        Assert.Equal(7, all.Length, "frames");
        Assert.Near(0, all[6].DistanceTo(flange), Tol, "position");
        Assert.Near(0, all[6].AngleTo(flange), 1e-7, "rotation");
    }

    [Test]
    public static void RotationStaysOrthonormal()
    {
        var p = UR10Kinematics.Forward([1.0, -2.0, 0.5, 2.5, -1.5, 3.0]);
        var (xx, xy, xz) = p.XAxis;
        var (yx, yy, yz) = p.YAxis;
        var (zx, zy, zz) = p.ZAxis;
        Assert.Near(1, xx * xx + xy * xy + xz * xz, Tol, "|x|");
        Assert.Near(1, yx * yx + yy * yy + yz * yz, Tol, "|y|");
        Assert.Near(0, xx * yx + xy * yy + xz * yz, Tol, "x.y");
        // z = x cross y (right-handed)
        Assert.Near(zx, xy * yz - xz * yy, Tol, "z.x");
        Assert.Near(zy, xz * yx - xx * yz, Tol, "z.y");
        Assert.Near(zz, xx * yy - xy * yx, Tol, "z.z");
    }

    [Test]
    public static void UrPoseRoundTrip()
    {
        double[][] poses =
        [
            [0.1, -0.2, 0.3, 0.0, 0.0, 0.0],
            [0.1, -0.2, 0.3, 0.5, -1.0, 0.2],
            [0.0, 0.0, 0.0, 0.0, 3.1, 0.0],
            [0.0, 0.0, 0.0, 0.0, Math.PI, 0.0],
            [0.0, 0.0, 0.0, Math.PI / Math.Sqrt(2), Math.PI / Math.Sqrt(2), 0.0],
        ];
        foreach (var p in poses)
        {
            var pose = Pose.FromUrPose(p);
            var back = Pose.FromUrPose(pose.ToUrPose());
            Assert.Near(0, pose.DistanceTo(back), Tol, "position");
            Assert.Near(0, pose.AngleTo(back), 1e-6, "rotation");
        }
    }

    [Test]
    public static void InverseUndoesPose()
    {
        var p = Pose.FromUrPose([0.4, 0.1, -0.7, 0.3, 1.2, -0.4]);
        var i = p.Multiply(p.Inverse());
        Assert.Near(0, i.DistanceTo(Pose.Identity), Tol, "position");
        Assert.Near(0, i.AngleTo(Pose.Identity), 1e-7, "rotation");
    }

    [Test]
    public static void RejectsBadJoints()
    {
        Assert.Throws<ArgumentException>(() => UR10Kinematics.Forward([0, 0, 0]), "3 joints");
        Assert.Throws<ArgumentException>(() => UR10Kinematics.Forward([0, 0, double.NaN, 0, 0, 0]), "NaN");
    }
}
