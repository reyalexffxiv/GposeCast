using System;
using System.Threading;
using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.Graphics.Render;

namespace GposeCast.Services;

/// <summary>
/// Suppresses SetBoneModelSpace only for body partial 0 of the active private-preview skeleton.
/// The target is suspended across owner Update and active only during the post-update render window.
/// </summary>
public sealed unsafe class CharaViewSetBoneModelSpaceGuard : IDisposable
{
    private const string SetBoneModelSpaceSignature = "48 8B C4 48 89 58 18 55 56 57 41 54 41 55 41 56 41 57 48 81 EC ?? ?? ?? ?? 0F 29 70 B8 0F 29 78 A8 44 0F 29 40 ?? 44 0F 29 48 ?? 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 ?? ?? ?? ?? 48 8B B1";

    private readonly Hook<SetBoneModelSpaceDelegate>? hook;
    private GuardIdentity? boundIdentity;
    private GuardSnapshot? activeSnapshot;
    private bool hookEnabled;
    private bool disposed;

    public bool IsAvailable { get; }
    public string ErrorMessage { get; } = string.Empty;

    private delegate ulong SetBoneModelSpaceDelegate(nint partial, ushort boneId, nint transform, bool enableSecondary, bool enablePropagate);

    public CharaViewSetBoneModelSpaceGuard()
    {
        try
        {
            hook = Plugin.GameInteropProvider.HookFromSignature<SetBoneModelSpaceDelegate>(
                SetBoneModelSpaceSignature,
                SetBoneModelSpaceDetour);
            IsAvailable = true;
        }
        catch (Exception ex)
        {
            ErrorMessage = "SetBoneModelSpace could not be initialized for this FFXIV build.";
            Plugin.Log.Error(ex, "[GposeCast] [BodyPose] SetBoneModelSpace hook initialization failed.");
            DisposeHook();
        }
    }

    public void SuspendForOwnerUpdate()
        => Volatile.Write(ref activeSnapshot, null);

    public bool ArmBodyPartial(Skeleton* skeleton, int viewGeneration, int characterGeneration, out string error)
    {
        error = string.Empty;

        if (!IsAvailable || hook is null)
        {
            error = string.IsNullOrWhiteSpace(ErrorMessage)
                ? "SetBoneModelSpace is unavailable."
                : ErrorMessage;
            return false;
        }

        if (skeleton == null || skeleton->PartialSkeletons == null || skeleton->PartialSkeletonCount == 0)
        {
            error = "Cannot arm SetBoneModelSpace: the owned body partial is unavailable.";
            return false;
        }

        var bodyPartial = skeleton->PartialSkeletons;
        var identity = new GuardIdentity((nint)skeleton, (nint)bodyPartial, viewGeneration, characterGeneration);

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
            Plugin.Log.Error(ex, "[GposeCast] [BodyPose] Failed to arm SetBoneModelSpace.");
            error = "Could not enable SetBoneModelSpace. Check /xllog.";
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

    private ulong SetBoneModelSpaceDetour(nint partial, ushort boneId, nint transform, bool enableSecondary, bool enablePropagate)
    {
        var snapshot = Volatile.Read(ref activeSnapshot);
        if (snapshot is not null && partial == snapshot.Identity.BodyPartial)
            return boneId;

        return hook!.Original(partial, boneId, transform, enableSecondary, enablePropagate);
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
            Plugin.Log.Warning(ex, "[GposeCast] [BodyPose] Failed to disable SetBoneModelSpace hook.");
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
            Plugin.Log.Warning(ex, "[GposeCast] [BodyPose] Failed to dispose SetBoneModelSpace hook.");
        }
    }

    private sealed record GuardIdentity(nint FfxivSkeleton, nint BodyPartial, int ViewGeneration, int CharacterGeneration);
    private sealed record GuardSnapshot(GuardIdentity Identity);
}
