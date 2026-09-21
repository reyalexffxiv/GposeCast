using System.Collections.Generic;
using System.Numerics;

namespace GposeCast.Models;

/// <summary>
/// Minimal standard .pose data needed by GPose Cast's private CharaView preview.
/// Appearance/equipment and actor world transforms intentionally live outside this model.
/// </summary>
public sealed class PoseDocument
{
    public Dictionary<string, PoseBoneTransform> Bones { get; } = new(System.StringComparer.Ordinal);
}

/// <summary>Model-space transform values serialized for one named pose bone.</summary>
public readonly record struct PoseBoneTransform(Vector3? Position, Quaternion? Rotation, Vector3? Scale);
