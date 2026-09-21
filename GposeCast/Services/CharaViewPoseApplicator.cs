using System;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.Quaternion;
using FFXIVClientStructs.Havok.Common.Base.Math.Vector;
using GposeCast.Models;

namespace GposeCast.Services;

/// <summary>
/// Applies standard .pose bone transforms directly to GPose Cast's private CharaView skeleton.
/// This is intentionally preview-only: no world actor pointer is accepted by this class.
/// </summary>
/// <remarks>
/// The preview starts from a captured CharaView reference pose for every application. Body transforms
/// use the existing model-space path. Face/hair partials (1/2) keep the preview actor's posed j_kao
/// placement and preserve the captured target actor's root-relative facial positions while importing
/// pose rotations. This matches the observed Brio result without importing source-face geometry.
/// </remarks>
public static unsafe class CharaViewPoseApplicator
{
    /// <summary>
    /// Immutable snapshot of the private CharaView skeleton before GPose Cast starts posing it.
    /// Restoring this before every pose prevents one library entry from leaking transforms into the next.
    /// </summary>
    public sealed class ReferencePose
    {
        internal nint SkeletonAddress { get; }
        internal PreviewTransform[]?[] Partials { get; }

        internal ReferencePose(nint skeletonAddress, PreviewTransform[]?[] partials)
        {
            SkeletonAddress = skeletonAddress;
            Partials = partials;
        }

        public bool Matches(Skeleton* skeleton) =>
            skeleton != null &&
            SkeletonAddress == (nint)skeleton &&
            (int)skeleton->PartialSkeletonCount == Partials.Length;
    }

    public static bool TryCaptureReference(Skeleton* skeleton, out ReferencePose? reference, out bool retryable, out string error)
    {
        reference = null;
        retryable = false;
        error = string.Empty;

        if (skeleton == null || skeleton->PartialSkeletons == null || skeleton->PartialSkeletonCount == 0)
        {
            retryable = true;
            error = "The 3D preview skeleton is not ready yet.";
            return false;
        }

        try
        {
            var partials = new PreviewTransform[]?[skeleton->PartialSkeletonCount];
            var captured = 0;

            for (var partialIndex = 0; partialIndex < skeleton->PartialSkeletonCount; partialIndex++)
            {
                var pose = skeleton->PartialSkeletons[partialIndex].GetHavokPose(0);
                if (!IsUsablePose(pose))
                    continue;

                var count = Math.Min((int)pose->Skeleton->Bones.Length, (int)pose->ModelPose.Length);
                if (count <= 0)
                    continue;

                var transforms = new PreviewTransform[count];
                for (var boneIndex = 0; boneIndex < count; boneIndex++)
                    transforms[boneIndex] = ReadModelTransform(pose, boneIndex);

                partials[partialIndex] = transforms;
                captured += count;
            }

            if (captured == 0)
            {
                retryable = true;
                error = "The 3D preview reference skeleton contains no readable bones.";
                return false;
            }

            reference = new ReferencePose((nint)skeleton, partials);
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Gpose Cast: failed to capture the private CharaView reference pose.");
            error = "Could not capture the 3D preview reference pose. Check /xllog.";
            return false;
        }
    }

    /// <summary>
    /// restore and write only partial skeleton 0 (body). Face/hair
    /// partials and connected attachment partials are not touched. The caller may then run the
    /// separate LocalPose synchronization step before rendering.
    /// </summary>
    public static bool TryApplyBodyOnly(
        Skeleton* skeleton,
        PoseDocument document,
        ReferencePose reference,
        out int appliedBones,
        out string error)
    {
        appliedBones = 0;
        error = string.Empty;

        if (skeleton == null || skeleton->PartialSkeletons == null || skeleton->PartialSkeletonCount == 0)
        {
            error = "The 3D preview skeleton is not ready yet.";
            return false;
        }

        if (!reference.Matches(skeleton))
        {
            error = "The 3D preview skeleton changed and its reference pose must be refreshed.";
            return false;
        }

        if (document.Bones.Count == 0)
        {
            error = "The selected pose contains no readable bones.";
            return false;
        }

        try
        {
            RestorePartialThroughHavokAccess(skeleton, reference, 0);
            appliedBones = ApplyPartialAbsoluteThroughHavokAccess(skeleton, 0, document);

            if (appliedBones == 0)
            {
                error = "None of the pose bones matched body partial 0 on the preview character.";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Gpose Cast: failed while applying the body-only ModelPose to the private CharaView skeleton.");
            error = "The body-only pose could not be applied to the 3D preview skeleton. Check /xllog.";
            return false;
        }
    }

    /// <summary>
    /// Produces a deterministic fingerprint of the current transforms for body-partial bones that
    /// also exist in the selected pose. It is read-only and used only to tell whether a subsequent
    /// CharaView Update preserved or replaced the selected body ModelPose write.
    /// </summary>
    private static bool TryFingerprintBody(
        Skeleton* skeleton,
        PoseDocument document,
        out string fingerprint,
        out int matchedBones)
    {
        fingerprint = string.Empty;
        matchedBones = 0;

        if (skeleton == null || skeleton->PartialSkeletons == null || skeleton->PartialSkeletonCount == 0)
            return false;

        var pose = skeleton->PartialSkeletons[0].GetHavokPose(0);
        if (!IsUsablePose(pose))
            return false;

        try
        {
            var builder = new StringBuilder();
            var bones = pose->Skeleton->Bones;
            for (var boneIndex = 1; boneIndex < bones.Length; boneIndex++)
            {
                var name = bones[boneIndex].Name.String;
                if (string.IsNullOrWhiteSpace(name) || !document.Bones.ContainsKey(name))
                    continue;

                var transform = ReadModelTransform(pose, boneIndex);
                builder.Append(name).Append('|')
                    .Append(BitConverter.SingleToInt32Bits(transform.Position.X)).Append(',')
                    .Append(BitConverter.SingleToInt32Bits(transform.Position.Y)).Append(',')
                    .Append(BitConverter.SingleToInt32Bits(transform.Position.Z)).Append('|')
                    .Append(BitConverter.SingleToInt32Bits(transform.Rotation.X)).Append(',')
                    .Append(BitConverter.SingleToInt32Bits(transform.Rotation.Y)).Append(',')
                    .Append(BitConverter.SingleToInt32Bits(transform.Rotation.Z)).Append(',')
                    .Append(BitConverter.SingleToInt32Bits(transform.Rotation.W)).Append('|')
                    .Append(BitConverter.SingleToInt32Bits(transform.Scale.X)).Append(',')
                    .Append(BitConverter.SingleToInt32Bits(transform.Scale.Y)).Append(',')
                    .Append(BitConverter.SingleToInt32Bits(transform.Scale.Z)).Append(';');
                matchedBones++;
            }

            if (matchedBones == 0)
                return false;

            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
            fingerprint = Convert.ToHexString(hash.AsSpan(0, 8));
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Gpose Cast: failed to fingerprint the private body ModelPose.");
            fingerprint = string.Empty;
            matchedBones = 0;
            return false;
        }
    }


    /// <summary>
    /// Synchronizes body partial 0 LocalPose from ModelPose. ModelPose can contain
    /// the selected transforms all the way through CharaView.Render while the visible model remains
    /// unchanged. This makes ModelPose authoritative, invalidates LocalPose, and asks Havok to
    /// rebuild local-space transforms from the selected model-space body pose.
    /// </summary>
    public static bool TrySyncBodyLocalSpace(
        Skeleton* skeleton,
        PoseDocument document,
        out string error)
    {
        error = string.Empty;

        if (skeleton == null || skeleton->PartialSkeletons == null || skeleton->PartialSkeletonCount == 0)
        {
            error = "The 3D preview skeleton is not ready yet.";
            return false;
        }

        var pose = skeleton->PartialSkeletons[0].GetHavokPose(0);
        if (!IsUsablePose(pose) || pose->LocalPose.Data == null || pose->LocalPose.Length <= 0)
        {
            error = "Body partial 0 does not expose a usable ModelPose/LocalPose pair.";
            return false;
        }

        try
        {
            // Make the selected ModelPose authoritative, invalidate LocalPose, then let Havok
            // rebuild body partial 0 local-space transforms before the preview is rendered.
            pose->ModelInSync = 1;
            pose->LocalInSync = 0;
            pose->SyncLocalSpace();

            var modelReadable = TryFingerprintBody(skeleton, document, out _, out var modelBones);
            var localReadable = TryFingerprintBodyLocal(skeleton, document, out _, out var localBones);
            if (!modelReadable || !localReadable || Math.Min(modelBones, localBones) == 0)
            {
                error = "Havok local-space sync returned, but the body ModelPose/LocalPose could not be validated afterward.";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Gpose Cast: body LocalPose synchronization failed.");
            error = "Could not synchronize the private body ModelPose into LocalPose. Check /xllog.";
            return false;
        }
    }

    /// <summary>Read-only fingerprint of LocalPose for body-partial bones present in the selected pose.</summary>
    private static bool TryFingerprintBodyLocal(
        Skeleton* skeleton,
        PoseDocument document,
        out string fingerprint,
        out int matchedBones)
    {
        fingerprint = string.Empty;
        matchedBones = 0;

        if (skeleton == null || skeleton->PartialSkeletons == null || skeleton->PartialSkeletonCount == 0)
            return false;

        var pose = skeleton->PartialSkeletons[0].GetHavokPose(0);
        if (!IsUsablePose(pose) || pose->LocalPose.Data == null || pose->LocalPose.Length <= 0)
            return false;

        try
        {
            var builder = new StringBuilder();
            var bones = pose->Skeleton->Bones;
            var count = Math.Min((int)bones.Length, (int)pose->LocalPose.Length);
            for (var boneIndex = 1; boneIndex < count; boneIndex++)
            {
                var name = bones[boneIndex].Name.String;
                if (string.IsNullOrWhiteSpace(name) || !document.Bones.ContainsKey(name))
                    continue;

                var qs = pose->LocalPose.Data + boneIndex;
                builder.Append(name).Append('|')
                    .Append(BitConverter.SingleToInt32Bits(qs->Translation.X)).Append(',')
                    .Append(BitConverter.SingleToInt32Bits(qs->Translation.Y)).Append(',')
                    .Append(BitConverter.SingleToInt32Bits(qs->Translation.Z)).Append('|')
                    .Append(BitConverter.SingleToInt32Bits(qs->Rotation.X)).Append(',')
                    .Append(BitConverter.SingleToInt32Bits(qs->Rotation.Y)).Append(',')
                    .Append(BitConverter.SingleToInt32Bits(qs->Rotation.Z)).Append(',')
                    .Append(BitConverter.SingleToInt32Bits(qs->Rotation.W)).Append('|')
                    .Append(BitConverter.SingleToInt32Bits(qs->Scale.X)).Append(',')
                    .Append(BitConverter.SingleToInt32Bits(qs->Scale.Y)).Append(',')
                    .Append(BitConverter.SingleToInt32Bits(qs->Scale.Z)).Append(';');
                matchedBones++;
            }

            if (matchedBones == 0)
                return false;

            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()));
            fingerprint = Convert.ToHexString(hash.AsSpan(0, 8));
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Gpose Cast: failed to fingerprint the private body LocalPose.");
            fingerprint = string.Empty;
            matchedBones = 0;
            return false;
        }
    }

    /// <summary>
    /// Body-only restore path. Every mutation obtains
    /// the bone through Havok's AccessBoneModelSpace API first so Havok can maintain its own dirty state.
    /// </summary>
    private static void RestorePartialThroughHavokAccess(Skeleton* modelSkeleton, ReferencePose reference, int partialIndex)
    {
        if (modelSkeleton == null || partialIndex < 0 || partialIndex >= modelSkeleton->PartialSkeletonCount ||
            partialIndex >= reference.Partials.Length || reference.Partials[partialIndex] is not { } stored)
            return;

        var pose = modelSkeleton->PartialSkeletons[partialIndex].GetHavokPose(0);
        if (!IsUsablePose(pose))
            return;

        var count = Math.Min(stored.Length, (int)pose->ModelPose.Length);
        for (var boneIndex = 0; boneIndex < count; boneIndex++)
            WriteModelTransformThroughHavokAccess(pose, boneIndex, stored[boneIndex]);
    }

    /// <summary>
    /// Body-only application path. Pose math is shared with the restore path;
    /// only the native mutation primitive changes from a raw ModelPose write to AccessBoneModelSpace.
    /// </summary>
    private static int ApplyPartialAbsoluteThroughHavokAccess(Skeleton* modelSkeleton, int partialIndex, PoseDocument document)
    {
        if (partialIndex < 0 || partialIndex >= modelSkeleton->PartialSkeletonCount)
            return 0;

        var partial = modelSkeleton->PartialSkeletons[partialIndex];
        var pose = partial.GetHavokPose(0);
        if (!IsUsablePose(pose))
            return 0;

        var applied = 0;
        var bones = pose->Skeleton->Bones;
        var firstBone = partialIndex == 0 ? 1 : 0;

        for (var boneIndex = firstBone; boneIndex < bones.Length; boneIndex++)
        {
            var name = bones[boneIndex].Name.String;
            if (string.IsNullOrWhiteSpace(name) || !document.Bones.TryGetValue(name, out var stored))
                continue;

            var initial = ReadModelTransform(pose, boneIndex);
            var target = initial;

            if (stored.Position is { } position)
            {
                if (!(partialIndex == 0 && string.Equals(name, "j_kao", StringComparison.Ordinal)))
                    target.Position = position;
            }

            if (stored.Rotation is { } rotation)
            {
                target.Rotation = partialIndex == 0 && boneIndex == 1
                    ? Quaternion.Identity
                    : NormalizeSafe(rotation);
            }

            WriteModelTransformThroughHavokAccess(pose, boneIndex, target);
            PropagateWithinPartialThroughHavokAccess(pose, boneIndex, target, initial);
            applied++;
        }

        return applied;
    }

    private static void PropagateWithinPartialThroughHavokAccess(hkaPose* pose, int boneIndex, PreviewTransform target, PreviewTransform initial)
    {
        if (!IsUsablePose(pose) || boneIndex < 0 || boneIndex >= pose->Skeleton->Bones.Length)
            return;

        var sourcePosition = target.Position;
        var deltaPosition = sourcePosition - initial.Position;
        var deltaRotation = NormalizeSafe(Quaternion.Multiply(target.Rotation, Quaternion.Inverse(initial.Rotation)));

        for (var index = boneIndex + 1; index < pose->Skeleton->Bones.Length; index++)
        {
            if (!IsDescendantOf(pose->Skeleton, index, boneIndex))
                continue;

            var current = ReadModelTransform(pose, index);
            var rotatedRelativePosition = Vector3.Transform(current.Position - sourcePosition, deltaRotation);
            current.Position = deltaPosition + sourcePosition + rotatedRelativePosition;
            current.Rotation = NormalizeSafe(Quaternion.Multiply(deltaRotation, current.Rotation));
            WriteModelTransformThroughHavokAccess(pose, index, current);
        }
    }

    private static void WriteModelTransformThroughHavokAccess(hkaPose* pose, int boneIndex, PreviewTransform transform)
    {
        if (!IsUsablePose(pose) || boneIndex < 0 || boneIndex >= pose->ModelPose.Length)
            throw new InvalidOperationException($"Invalid body ModelPose access for bone {boneIndex}.");

        // Obtain the mutable model-space bone through Havok
        // rather than writing pose->ModelPose.Data directly. DontPropagate preserves our established
        // explicit propagation math while letting Havok update its per-bone dirty bookkeeping.
        var qs = pose->AccessBoneModelSpace(boneIndex, hkaPose.PropagateOrNot.DontPropagate);
        if (qs == null)
            throw new InvalidOperationException($"AccessBoneModelSpace returned null for body bone {boneIndex}.");

        qs->Translation = new hkVector4f
        {
            X = transform.Position.X,
            Y = transform.Position.Y,
            Z = transform.Position.Z,
            W = 0f,
        };
        qs->Rotation = new hkQuaternionf
        {
            X = transform.Rotation.X,
            Y = transform.Rotation.Y,
            Z = transform.Rotation.Z,
            W = transform.Rotation.W,
        };
        qs->Scale = new hkVector4f
        {
            X = transform.Scale.X,
            Y = transform.Scale.Y,
            Z = transform.Scale.Z,
            W = 0f,
        };
    }

    private static bool IsDescendantOf(hkaSkeleton* skeleton, int bone, int parent)
    {
        if (skeleton == null || bone < 0 || bone >= skeleton->ParentIndices.Length)
            return false;

        var cursor = skeleton->ParentIndices[bone];
        var guard = 0;
        while (cursor >= 0 && cursor < skeleton->ParentIndices.Length && guard++ < skeleton->ParentIndices.Length)
        {
            if (cursor == parent)
                return true;
            cursor = skeleton->ParentIndices[cursor];
        }

        return false;
    }

    private static bool IsUsablePose(hkaPose* pose) =>
        pose != null && pose->Skeleton != null && pose->ModelPose.Data != null && pose->ModelPose.Length > 0;

    private static PreviewTransform ReadModelTransform(hkaPose* pose, int boneIndex)
    {
        if (!IsUsablePose(pose) || boneIndex < 0 || boneIndex >= pose->ModelPose.Length)
            return default;

        var qs = pose->ModelPose.Data + boneIndex;
        return new PreviewTransform(
            new Vector3(qs->Translation.X, qs->Translation.Y, qs->Translation.Z),
            NormalizeSafe(new Quaternion(qs->Rotation.X, qs->Rotation.Y, qs->Rotation.Z, qs->Rotation.W)),
            new Vector3(qs->Scale.X, qs->Scale.Y, qs->Scale.Z));
    }

    private static Quaternion NormalizeSafe(Quaternion value)
    {
        var lengthSquared = value.LengthSquared();
        return !float.IsFinite(lengthSquared) || lengthSquared < 0.000001f
            ? Quaternion.Identity
            : Quaternion.Normalize(value);
    }

    internal record struct PreviewTransform(Vector3 Position, Quaternion Rotation, Vector3 Scale);
}
