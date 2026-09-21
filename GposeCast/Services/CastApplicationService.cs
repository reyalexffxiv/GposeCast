using System;
using GposeCast.Models;

namespace GposeCast.Services;

/// <summary>
/// Coordinates CAST workflow consequences that must not depend on the main window lifetime.
/// </summary>
public sealed class CastApplicationService : IDisposable
{
    private readonly ActorScannerService actorScanner;
    private readonly CastGroupService castGroup;
    private readonly VisibilityService visibility;
    private readonly GposeImportService gposeImport;
    private readonly Configuration configuration;

    public event Action<ActorEntry>? ActorSelectionRequested;

    public CastApplicationService(
        ActorScannerService actorScanner,
        CastGroupService castGroup,
        VisibilityService visibility,
        GposeImportService gposeImport,
        Configuration configuration)
    {
        this.actorScanner = actorScanner;
        this.castGroup = castGroup;
        this.visibility = visibility;
        this.gposeImport = gposeImport;
        this.configuration = configuration;

        gposeImport.ImportCompleted += OnImportCompleted;
    }

    public void AddToPicked(ActorEntry actor)
    {
        castGroup.Add(actor);
        ActorSelectionRequested?.Invoke(actor);

        if (visibility.IsIsolationActive)
            visibility.Restore(actor.Key);
    }

    public void ToggleIsolation()
    {
        if (visibility.IsIsolationActive)
        {
            visibility.StopIsolation();
            return;
        }

        var isolationCandidates = actorScanner.ScanIsolationCandidates(
            configuration.HideNpcs,
            configuration.HideMinionsAndPets,
            configuration.AllowExperimentalNonPlayerHiding);

        visibility.StartIsolation(isolationCandidates, castGroup.PickedActors);
    }

    public void RestoreSourcesAndClear()
    {
        visibility.StopIsolation();
        castGroup.Clear();
    }

    private void OnImportCompleted(ActorEntry importedActor, bool addToPickedAfterImport)
    {
        ActorSelectionRequested?.Invoke(importedActor);

        if (!addToPickedAfterImport)
            return;

        castGroup.Add(importedActor);
        if (visibility.IsIsolationActive)
            visibility.Restore(importedActor.Key);
    }

    public void Dispose()
    {
        gposeImport.ImportCompleted -= OnImportCompleted;
    }
}
