using System;
using System.Threading;
using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;
using FFXIVClientStructs.Havok.Animation.Rig;

namespace GposeCast.Services;

/// <summary>
/// Suppresses SyncModelSpace only for the active private-preview body hkaPose. The target is
/// suspended across owner Update and active only during the post-update render window.
/// </summary>
public sealed unsafe class CharaViewSyncModelSpaceGuard : IDisposable
{
    private const string SyncModelSpaceSignature = "48 83 EC 18 80 79 38 00";

    private readonly Hook<SyncModelSpaceDelegate>? hook;
    private GuardIdentity? boundIdentity;
    private GuardSnapshot? activeSnapshot;
    private bool hookEnabled;
    private bool disposed;

    public bool IsAvailable { get; }
    public string ErrorMessage { get; } = string.Empty;

    private delegate void SyncModelSpaceDelegate(hkaPose* pose);

    public CharaViewSyncModelSpaceGuard()
    {
        try
        {
            hook = Plugin.GameInteropProvider.HookFromSignature<SyncModelSpaceDelegate>(
                SyncModelSpaceSignature,
                SyncModelSpaceDetour);
            IsAvailable = true;
        }
        catch (Exception ex)
        {
            ErrorMessage = "SyncModelSpace could not be initialized for this FFXIV build.";
            Plugin.Log.Error(ex, "[GposeCast] [BodyPose] SyncModelSpace hook initialization failed.");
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
                ? "SyncModelSpace is unavailable."
                : ErrorMessage;
            return false;
        }

        if (skeleton == null || skeleton->PartialSkeletons == null || skeleton->PartialSkeletonCount == 0)
        {
            error = "Cannot arm SyncModelSpace: the owned body partial is unavailable.";
            return false;
        }

        var bodyPartial = skeleton->PartialSkeletons;
        var bodyPose = bodyPartial->GetHavokPose(0);
        if (bodyPose == null || bodyPose->Skeleton == null)
        {
            error = "Cannot arm SyncModelSpace: the owned body hkaPose is unavailable.";
            return false;
        }

        var identity = new GuardIdentity(
            (nint)skeleton,
            (nint)bodyPartial,
            (nint)bodyPose,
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
            Plugin.Log.Error(ex, "[GposeCast] [BodyPose] Failed to arm SyncModelSpace.");
            error = "Could not enable SyncModelSpace. Check /xllog.";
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

    private void SyncModelSpaceDetour(hkaPose* pose)
    {
        var snapshot = Volatile.Read(ref activeSnapshot);
        if (snapshot is not null && pose != null && (nint)pose == snapshot.Identity.BodyPose)
            return;

        hook!.Original(pose);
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
            Plugin.Log.Warning(ex, "[GposeCast] [BodyPose] Failed to disable SyncModelSpace hook.");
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
            Plugin.Log.Warning(ex, "[GposeCast] [BodyPose] Failed to dispose SyncModelSpace hook.");
        }
    }

    private sealed record GuardIdentity(
        nint FfxivSkeleton,
        nint BodyPartial,
        nint BodyPose,
        int ViewGeneration,
        int CharacterGeneration);

    private sealed record GuardSnapshot(GuardIdentity Identity);
}
