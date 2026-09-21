using System;
using System.Threading;
using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;

namespace GposeCast.Services;

/// <summary>
/// Redirects CalcBoneModelSpace only for the active private-preview body pose. The target is
/// suspended across owner Update and re-armed only for the post-update render window.
/// </summary>
public sealed unsafe class CharaViewCalcBoneModelSpaceGuard : IDisposable
{
    private const string CalcBoneModelSpaceSignature = "40 53 48 83 EC 10 4C 8B 49 28";

    private readonly Hook<CalcBoneModelSpaceDelegate>? hook;
    private GuardIdentity? boundIdentity;
    private GuardSnapshot? activeSnapshot;
    private bool hookEnabled;
    private bool disposed;

    public bool IsAvailable { get; }
    public string ErrorMessage { get; } = string.Empty;

    private delegate hkQsTransformf* CalcBoneModelSpaceDelegate(hkaPose* pose, int boneIndex);

    public CharaViewCalcBoneModelSpaceGuard()
    {
        try
        {
            hook = Plugin.GameInteropProvider.HookFromSignature<CalcBoneModelSpaceDelegate>(
                CalcBoneModelSpaceSignature,
                CalcBoneModelSpaceDetour);
            IsAvailable = true;
        }
        catch (Exception ex)
        {
            ErrorMessage = "CalcBoneModelSpace could not be initialized for this FFXIV build.";
            Plugin.Log.Error(ex, "[GposeCast] [BodyPose] CalcBoneModelSpace hook initialization failed.");
            DisposeHook();
        }
    }

    public void SuspendForOwnerUpdate()
        => Volatile.Write(ref activeSnapshot, null);

    public bool ArmBodyPose(Skeleton* skeleton, int viewGeneration, int characterGeneration, out string error)
    {
        error = string.Empty;

        if (!IsAvailable || hook is null)
        {
            error = string.IsNullOrWhiteSpace(ErrorMessage)
                ? "CalcBoneModelSpace is unavailable."
                : ErrorMessage;
            return false;
        }

        if (skeleton == null || skeleton->PartialSkeletons == null || skeleton->PartialSkeletonCount == 0)
        {
            error = "Cannot arm CalcBoneModelSpace: the owned body skeleton is unavailable.";
            return false;
        }

        var pose = skeleton->PartialSkeletons[0].GetHavokPose(0);
        if (pose == null || pose->Skeleton == null || pose->ModelPose.Data == null || pose->ModelPose.Length <= 0)
        {
            error = "Cannot arm CalcBoneModelSpace: body partial 0 does not expose a usable hkaPose ModelPose.";
            return false;
        }

        var identity = new GuardIdentity(
            (nint)skeleton,
            (nint)pose,
            (nint)pose->Skeleton,
            viewGeneration,
            characterGeneration);

        if (boundIdentity is null || !boundIdentity.Equals(identity))
        {
            Volatile.Write(ref activeSnapshot, null);
            boundIdentity = identity;
        }

        try
        {
            Volatile.Write(ref activeSnapshot, new GuardSnapshot(identity));
            EnsureHookEnabled();
            return true;
        }
        catch (Exception ex)
        {
            Volatile.Write(ref activeSnapshot, null);
            Plugin.Log.Error(ex, "[GposeCast] [BodyPose] Failed to arm CalcBoneModelSpace.");
            error = "Could not enable CalcBoneModelSpace. Check /xllog.";
            return false;
        }
    }

    public void Clear(string reason)
    {
        _ = reason;
        Volatile.Write(ref activeSnapshot, null);
        boundIdentity = null;
        DisableHook();
    }

    public void Dispose()
    {
        if (disposed)
            return;

        Clear("dispose");
        DisposeHook();
        disposed = true;
    }

    private hkQsTransformf* CalcBoneModelSpaceDetour(hkaPose* pose, int boneIndex)
    {
        var snapshot = Volatile.Read(ref activeSnapshot);
        if (snapshot is not null && pose != null && (nint)pose == snapshot.Identity.BodyPose)
        {
            if ((nint)pose->Skeleton == snapshot.Identity.HavokSkeleton &&
                pose->ModelPose.Data != null &&
                boneIndex >= 0 &&
                boneIndex < pose->ModelPose.Length &&
                boneIndex < (int)pose->Skeleton->Bones.Length)
            {
                return pose->ModelPose.Data + boneIndex;
            }
        }

        return hook!.Original(pose, boneIndex);
    }

    private void EnsureHookEnabled()
    {
        if (hookEnabled || hook is null)
            return;

        hook.Enable();
        hookEnabled = true;
    }

    private void DisableHook()
    {
        if (!hookEnabled)
            return;

        try
        {
            hook?.Disable();
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[GposeCast] [BodyPose] Failed to disable CalcBoneModelSpace hook.");
        }

        hookEnabled = false;
    }

    private void DisposeHook()
    {
        try
        {
            hook?.Dispose();
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "[GposeCast] [BodyPose] Failed to dispose CalcBoneModelSpace hook.");
        }
    }

    private sealed record GuardIdentity(
        nint FfxivSkeleton,
        nint BodyPose,
        nint HavokSkeleton,
        int ViewGeneration,
        int CharacterGeneration);

    private sealed record GuardSnapshot(GuardIdentity Identity);
}
