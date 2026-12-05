using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Dalamud.Game.ClientState.Objects.Enums;
using GposeCast.Models;
using NativeCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace GposeCast.Services;

/// <summary>
/// Applies local actor visibility changes for manual hides and picked-group isolation.
/// </summary>
/// <remarks>
/// Visibility is implemented by changing native Character.Alpha. This is local to the
/// client and is restored on isolation stop, GPose exit, or plugin disposal.
/// </remarks>
public sealed class VisibilityService
{
    private const float HiddenAlpha = 0.0f;
    private const ushort AirQuotesActionTimelineId = 688;
    private const int EmoteVfxScrubDelayFrames = 2;
    private const int MaxSustainedEmoteVfxScrubsPerFrame = 16;

    private readonly ActorScannerService actorScanner;
    private readonly Configuration configuration;
    private readonly Dictionary<ActorKey, HiddenActorState> hiddenActors = new();
    private readonly Dictionary<ActorKey, PendingScrubHide> pendingScrubHides = new();
    private readonly HashSet<ActorKey> sustainedEmoteVfxScrubs = new();
    private int sustainedEmoteVfxScrubCursor;
    private bool emoteVfxScrubUnavailable;

    /// <summary>Creates a visibility service backed by the scanner for live actor lookup.</summary>
    public VisibilityService(ActorScannerService actorScanner, Configuration configuration)
    {
        this.actorScanner = actorScanner;
        this.configuration = configuration;
    }

    /// <summary>Number of actors currently tracked as hidden by this plugin.</summary>
    public int HiddenCount => hiddenActors.Count;

    /// <summary>Whether the picked-group isolation rule is currently active.</summary>
    public bool IsIsolationActive { get; private set; }

    /// <summary>Returns true when the actor key is currently hidden by this plugin.</summary>
    public bool IsHidden(ActorKey key) => hiddenActors.ContainsKey(key);

    /// <summary>Hides one actor manually from the compact actor table.</summary>
    public bool HideActor(ActorEntry actor) => Hide(actor, allowLocalPlayer: false, reason: "manual hide");

    /// <summary>Starts isolation and immediately enforces it once.</summary>
    public void StartIsolation(IReadOnlyCollection<ActorEntry> visibleActors, IReadOnlyCollection<ActorEntry> pickedActors)
    {
        if (pickedActors.Count == 0)
        {
            Plugin.Log.Warning("Gpose Cast: refusing to isolate because the picked group is empty.");
            return;
        }

        IsIsolationActive = true;
        EnforceIsolation(visibleActors, pickedActors);
    }

    /// <summary>Stops isolation and restores every actor hidden by the plugin.</summary>
    public void StopIsolation()
    {
        IsIsolationActive = false;
        pendingScrubHides.Clear();
        sustainedEmoteVfxScrubs.Clear();
        sustainedEmoteVfxScrubCursor = 0;
        RestoreAll();
    }

    /// <summary>
    /// Re-applies the isolation rule to all currently loaded candidates.
    /// </summary>
    public void EnforceIsolation(IReadOnlyCollection<ActorEntry> visibleActors, IReadOnlyCollection<ActorEntry> pickedActors)
    {
        if (!IsIsolationActive)
            return;

        var picked = pickedActors.ToList();
        var pickedKeys = picked.Select(actor => actor.Key).ToList();
        var pickedNames = picked
            .Where(actor => actor.IsPlayerCharacter)
            .Select(actor => actor.DisplayName)
            .Where(name => !string.IsNullOrWhiteSpace(name) && name != "<unnamed>")
            .ToHashSet(StringComparer.Ordinal);
        var pickedGposePlayerNames = picked
            .Where(actor => actor.IsPlayerCharacter && actor.IsGposeActor)
            .Select(actor => actor.DisplayName)
            .Where(name => !string.IsNullOrWhiteSpace(name) && name != "<unnamed>")
            .ToHashSet(StringComparer.Ordinal);
        var localPlayerKeys = visibleActors
            .Where(actor => actor.IsLocalPlayer)
            .Select(actor => actor.Key)
            .ToHashSet();

        foreach (var actor in visibleActors)
        {
            // Name matching keeps imported GPose clones and their original world actor
            // aligned. Exact key matching still handles pets/NPCs/unnamed objects.
            var samePickedPlayerName = actor.IsPlayerCharacter
                && pickedNames.Contains(actor.DisplayName)
                && (!pickedGposePlayerNames.Contains(actor.DisplayName) || actor.IsGposeActor || actor.IsLocalPlayer);
            var linkedLocalPlayerChild = IsLinkedCompanionActor(actor)
                && actor.ParentKey is { } localParentKey
                && localPlayerKeys.Contains(localParentKey);
            var shouldStayVisible = actor.IsLocalPlayer
                || linkedLocalPlayerChild
                || samePickedPlayerName
                || pickedKeys.Any(key => key.Equals(actor.Key));

            if (shouldStayVisible)
            {
                if (IsHidden(actor.Key))
                    Restore(actor.Key);

                continue;
            }

            Hide(actor, allowLocalPlayer: false, reason: "group isolation", allowLinkedCompanion: IsLinkedCompanionActor(actor));
        }
    }

    /// <summary>
    /// Completes delayed isolation hides that first played a harmless local animation to
    /// clear lingering emote VFX such as glowsticks. Called from Framework.Update.
    /// </summary>
    public void ProcessPendingIsolationWork()
    {
        ProcessPendingEmoteVfxScrubHides();
        ProcessSustainedEmoteVfxScrubs();
    }

    /// <summary>Completes delayed hides after the first local animation scrub has had time to clear active VFX.</summary>
    private void ProcessPendingEmoteVfxScrubHides()
    {
        if (pendingScrubHides.Count == 0)
            return;

        foreach (var (key, pending) in pendingScrubHides.ToArray())
        {
            if (pending.RemainingFrames > 0)
            {
                pendingScrubHides[key] = pending with { RemainingFrames = pending.RemainingFrames - 1 };
                continue;
            }

            pendingScrubHides.Remove(key);
            if (Hide(pending.Actor, pending.AllowLocalPlayer, pending.Reason, pending.AllowFashionAccessory, pending.AllowLinkedCompanion, skipEmoteVfxScrub: true)
                && !emoteVfxScrubUnavailable && IsIsolationActive && configuration.ClearEmoteVfxOnIsolation)
                sustainedEmoteVfxScrubs.Add(key);
        }
    }

    /// <summary>
    /// Keeps already-hidden isolation actors on a harmless local timeline so looping emote
    /// VFX do not re-emit after the first scrub. This only runs for actors hidden by
    /// isolation and stops as soon as isolation/restoration cleanup runs.
    /// </summary>
    private void ProcessSustainedEmoteVfxScrubs()
    {
        if (sustainedEmoteVfxScrubs.Count == 0)
            return;

        if (emoteVfxScrubUnavailable || !IsIsolationActive || !configuration.ClearEmoteVfxOnIsolation)
        {
            sustainedEmoteVfxScrubs.Clear();
            sustainedEmoteVfxScrubCursor = 0;
            return;
        }

        var keys = sustainedEmoteVfxScrubs.ToArray();
        if (keys.Length == 0)
            return;

        if (sustainedEmoteVfxScrubCursor >= keys.Length)
            sustainedEmoteVfxScrubCursor = 0;

        var processed = 0;
        var scanned = 0;
        while (processed < MaxSustainedEmoteVfxScrubsPerFrame && scanned < keys.Length)
        {
            var key = keys[sustainedEmoteVfxScrubCursor];
            sustainedEmoteVfxScrubCursor = (sustainedEmoteVfxScrubCursor + 1) % keys.Length;
            scanned++;

            if (!hiddenActors.TryGetValue(key, out var state))
            {
                sustainedEmoteVfxScrubs.Remove(key);
                continue;
            }

            var live = actorScanner.FindAnyCurrent(key, state.Name, state.ObjectKind);
            if (live is null || live.Address == nint.Zero || !live.IsPlayerCharacter || live.IsLocalPlayer)
            {
                sustainedEmoteVfxScrubs.Remove(key);
                continue;
            }

            TryApplyEmoteVfxScrub(live);
            if (emoteVfxScrubUnavailable)
                break;

            processed++;
        }
    }

    /// <summary>Applies alpha hide to a live actor and stores the original alpha.</summary>
    private bool Hide(ActorEntry actor, bool allowLocalPlayer, string reason, bool allowFashionAccessory = false, bool allowLinkedCompanion = false, bool skipEmoteVfxScrub = false)
    {
        if (actor.IsLocalPlayer && !allowLocalPlayer)
        {
            Plugin.Log.Warning("Gpose Cast: refusing to hide local player.");
            return false;
        }

        var live = actorScanner.FindAnyCurrent(actor.Key, actor.Name, actor.ObjectKind);
        if (live is null || live.Address == nint.Zero)
        {
            Plugin.Log.Warning("Gpose Cast: actor is not currently loaded, cannot hide.");
            return false;
        }

        if (!CanAlphaHide(live, allowFashionAccessory, allowLinkedCompanion))
        {
            Plugin.Log.Debug($"Gpose Cast: skipped non-player alpha hide for {live.DisplayName} ({live.ObjectKind}).");
            return false;
        }

        if (hiddenActors.ContainsKey(live.Key))
            return true;

        if (!skipEmoteVfxScrub && TryQueueEmoteVfxScrubBeforeHide(live, allowLocalPlayer, reason, allowFashionAccessory, allowLinkedCompanion))
            return true;

        try
        {
            unsafe
            {
                var native = (NativeCharacter*)live.Address;
                var originalAlpha = native->Alpha;

                hiddenActors[live.Key] = new HiddenActorState(live.Key, live.Name, live.DisplayName, live.ObjectKind, originalAlpha);
                native->Alpha = HiddenAlpha;
            }

            // Avoid per-frame log spam while isolation repeatedly enforces itself in busy areas.
            if (reason != "group isolation")
                Plugin.Log.Information($"Gpose Cast: {reason} applied to {live.DisplayName}.");

            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, $"Gpose Cast: failed to hide {live.DisplayName}.");
            hiddenActors.Remove(live.Key);
            return false;
        }
    }

    /// <summary>
    /// Queues a one-shot local animation scrub before isolation hides a player. Some emote
    /// VFX, notably glowsticks, can remain visible if the actor is alpha-hidden while the
    /// emote is still active. Playing a basic non-VFX timeline first gives the client one
    /// or two frames to release those effects before the hide is applied.
    /// </summary>
    private bool TryQueueEmoteVfxScrubBeforeHide(ActorEntry live, bool allowLocalPlayer, string reason, bool allowFashionAccessory, bool allowLinkedCompanion)
    {
        if (!configuration.ClearEmoteVfxOnIsolation)
            return false;

        if (reason != "group isolation")
            return false;

        if (!live.IsPlayerCharacter || live.IsLocalPlayer || live.Address == nint.Zero)
            return false;

        if (pendingScrubHides.ContainsKey(live.Key))
            return true;

        if (emoteVfxScrubUnavailable || !TryApplyEmoteVfxScrub(live))
            return false;

        pendingScrubHides[live.Key] = new PendingScrubHide(
            live,
            allowLocalPlayer,
            reason,
            allowFashionAccessory,
            allowLinkedCompanion,
            EmoteVfxScrubDelayFrames);

        return true;
    }

    /// <summary>
    /// Applies the local-only animation used to clear lingering emote VFX before hiding.
    /// This uses the character timeline directly and does not send a chat command or talk
    /// to the server. The timeline id is the base-game Air Quotes animation seen in Brio as
    /// "Air Quotes / 688 emote/airquotes".
    /// </summary>
    private bool TryApplyEmoteVfxScrub(ActorEntry actor)
    {
        if (emoteVfxScrubUnavailable || actor.Address == nint.Zero)
            return false;

        try
        {
            return PlayEmoteVfxScrubTimeline(actor.Address);
        }
        catch (Exception ex)
        {
            // Optional native functionality must not prevent alpha hiding. Stop retrying
            // for this plugin lifetime, but leave pending hides to finish normally.
            emoteVfxScrubUnavailable = true;
            sustainedEmoteVfxScrubs.Clear();
            sustainedEmoteVfxScrubCursor = 0;
            Plugin.Log.Warning(ex, $"Gpose Cast: emote VFX scrub failed for {actor.DisplayName}; disabling VFX scrubbing until plugin reload. Normal actor isolation remains available.");
            return false;
        }
    }

    // Keep the native API call out of the caller's JIT compilation. A changed managed
    // signature can throw MissingMethodException before a method's own try block runs.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe bool PlayEmoteVfxScrubTimeline(nint address)
    {
        var native = (NativeCharacter*)address;
        return native != null && native->Timeline.PlayActionTimeline(AirQuotesActionTimelineId);
    }

    /// <summary>Restores a single hidden actor if it is still loaded.</summary>
    public bool Restore(ActorKey key)
    {
        pendingScrubHides.Remove(key);
        sustainedEmoteVfxScrubs.Remove(key);
        if (sustainedEmoteVfxScrubs.Count == 0)
            sustainedEmoteVfxScrubCursor = 0;

        if (!hiddenActors.TryGetValue(key, out var state))
            return false;

        var live = actorScanner.FindAnyCurrent(key, state.Name, state.ObjectKind);
        if (live is null || live.Address == nint.Zero)
        {
            Plugin.Log.Debug($"Gpose Cast: cannot restore {state.DisplayName}, actor is not currently loaded.");
            hiddenActors.Remove(key);
            return false;
        }

        try
        {
            if (!CanRestoreAlpha(live))
            {
                hiddenActors.Remove(key);
                Plugin.Log.Warning($"Gpose Cast: skipped restore for {state.DisplayName} because the current actor is not a supported restore target.");
                return false;
            }

            unsafe
            {
                var native = (NativeCharacter*)live.Address;
                native->Alpha = state.OriginalAlpha;
            }

            hiddenActors.Remove(key);
            Plugin.Log.Information($"Gpose Cast: restored {state.DisplayName}.");
            return true;
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, $"Gpose Cast: failed to restore {state.DisplayName}.");
            return false;
        }
    }

    /// <summary>True for owned child actors that should travel with a picked player/mount import.</summary>
    private static bool IsLinkedCompanionActor(ActorEntry actor) => actor.IsFashionAccessory || actor.IsCompanionLike;

    /// <summary>Returns true when native alpha writes are allowed for this actor.</summary>
    private bool CanAlphaHide(ActorEntry actor, bool allowFashionAccessory = false, bool allowLinkedCompanion = false)
    {
        if (actor.IsLocalPlayer)
            return false;

        if (!actor.CanNativeAlphaHide)
            return false;

        if (allowFashionAccessory && actor.IsFashionAccessory)
            return true;

        if (allowLinkedCompanion && IsLinkedCompanionActor(actor))
            return true;

        // Player characters are the stable/core path. Optional non-player hiding only
        // applies to character-like NPCs, companions, minions, mounts, and ornaments.
        return actor.IsPlayerCharacter
            || (configuration.AllowExperimentalNonPlayerHiding && (actor.IsNpcLike || actor.IsCompanionLike));
    }

    /// <summary>Returns true when restoring alpha is allowed for an actor already hidden by this plugin.</summary>
    private static bool CanRestoreAlpha(ActorEntry actor)
    {
        // Restore must not depend on the current optional-hiding toggle. If the user hid
        // a non-player actor while the toggle was enabled and later disables it, the plugin
        // must still be allowed to undo its own alpha write.
        return !actor.IsLocalPlayer && actor.CanNativeAlphaHide;
    }

    /// <summary>Restores all actors hidden by the plugin.</summary>
    public void RestoreAll()
    {
        pendingScrubHides.Clear();
        sustainedEmoteVfxScrubs.Clear();
        sustainedEmoteVfxScrubCursor = 0;

        foreach (var key in new List<ActorKey>(hiddenActors.Keys))
            Restore(key);

        hiddenActors.Clear();
    }

    /// <summary>Original alpha state for one hidden actor.</summary>
    private readonly record struct HiddenActorState(ActorKey Key, string Name, string DisplayName, ObjectKind ObjectKind, float OriginalAlpha);

    /// <summary>Pending delayed hide after an emote-VFX scrub timeline has been played.</summary>
    private readonly record struct PendingScrubHide(ActorEntry Actor, bool AllowLocalPlayer, string Reason, bool AllowFashionAccessory, bool AllowLinkedCompanion, int RemainingFrames);
}
