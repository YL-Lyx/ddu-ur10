using DDU.UR10.Core.State;
using DDU.UR10.Vision.Calibration;

namespace DDU.UR10.Vision;

/// <summary>
/// The live camera as Phone Camera passes it on: the hub, and the robot session and calibration it was given, so a
/// component that takes its own pictures (Capture Views) gets them posed like Phone Camera's Image.
/// </summary>
public sealed record LiveCamera(CameraHub Hub, IJointHistory? History, CameraCalibration? Calibration)
{
    /// <summary>A frame with the joint angles, flange and camera pose at its capture time, and the intrinsics.</summary>
    public CameraImage Locate(CameraFrame frame) => CameraImage.Locate(frame, History, Calibration?.HandEye, Calibration?.Info);
}
